using IdlingLightManager.Interop;
using IdlingLightManager.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Services;

/// <summary>
/// Background service that monitors mouse/keyboard idle time and controls the light according to the threshold.
/// </summary>
/// <param name="lightControl">The service that controls the light.</param>
/// <param name="opts">The idle detection options.</param>
/// <param name="inputSource">The tracker of the most recent input source, logged when activity is detected.</param>
/// <param name="logger">The logger.</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated by dependency injection.")]
internal sealed partial class IdleDetectionService(
    LightControlService lightControl,
    IOptions<IdleDetectionOptions> opts,
    InputSourceTracker inputSource,
    ILogger<IdleDetectionService> logger) : BackgroundService
{
    /// <summary>Light control service.</summary>
    private readonly LightControlService _lightControl = lightControl;

    /// <summary>Tracker of the most recent input source.</summary>
    private readonly InputSourceTracker _inputSource = inputSource;

    /// <summary>Idle detection options.</summary>
    private readonly IdleDetectionOptions _opts = opts.Value;

    /// <summary>Logger.</summary>
    private readonly ILogger<IdleDetectionService> _logger = logger;

    /// <summary>Semaphore that serializes state transitions and prevents the parallel loops from sending duplicate API calls.</summary>
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    /// <summary>Current light state: <c>true</c> = ON, <c>false</c> = OFF.</summary>
    private volatile bool _isLightOn = true;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> at which the light was turned OFF; the start of the cooldown window.
    /// A monotonic tick keeps a system clock change from shifting the cooldown.
    /// Access only while holding <see cref="_stateLock"/>.
    /// </summary>
    private long? _lightOffTick;

    /// <summary>Whether the last idle-time query failed; set to 1 while <c>GetLastInputInfo</c> keeps failing so that one failure streak is logged once. Updated with <see cref="Interlocked"/>.</summary>
    private int _idleQueryFailing;

    /// <summary>Tick of the empty mouse report whose ignoring was last logged; keeps one report from being logged on every check. Updated with <see cref="Interlocked"/>.</summary>
    private long _lastIgnoredLoggedTick;

    /// <summary>Tick of the injected hook event whose ignoring was last logged; keeps one event from being logged on every check. Updated with <see cref="Interlocked"/>.</summary>
    private long _lastIgnoredInjectedLoggedTick;

    /// <summary>
    /// A failed send that the retry loop still has to deliver.
    /// </summary>
    /// <param name="State">The state to deliver: <see langword="true"/> = ON, <see langword="false"/> = OFF.</param>
    /// <param name="Manual">Whether a manual operation caused it; an automatic one is dropped when it no longer matches the idle state.</param>
    /// <param name="RestartCooldownOnOff">Whether a successful OFF restarts the cooldown.</param>
    private readonly record struct PendingSend(bool State, bool Manual, bool RestartCooldownOnOff);

    /// <summary>
    /// The failed send awaiting a retry, if any. Replaced by every newer send.
    /// Access only while holding <see cref="_stateLock"/>.
    /// </summary>
    private PendingSend? _pending;

    /// <summary>
    /// A send whose request is on the wire while <see cref="_stateLock"/> is released, so a transition or a manual operation can take the lock and cancel it.
    /// </summary>
    /// <param name="state">The state being sent: <see langword="true"/> = ON, <see langword="false"/> = OFF.</param>
    /// <param name="cts">Cancels the request; owned and disposed by the sending method.</param>
    private sealed class InFlightSend(bool state, CancellationTokenSource cts)
    {
        /// <summary>Gets the state being sent: <see langword="true"/> = ON, <see langword="false"/> = OFF.</summary>
        public bool State { get; } = state;

        /// <summary>Cancels the request.</summary>
        public void Cancel()
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The send already finished and disposed its source; there is nothing left to cancel
            }
        }
    }

    /// <summary>
    /// The send whose request is in flight, if any. Loops do not start another send while it is set.
    /// Access only while holding <see cref="_stateLock"/>; the one exception is the lock-free read in <see cref="CancelInFlight"/>.
    /// </summary>
    private InFlightSend? _inFlight;

    /// <summary>
    /// Time budget (lock wait plus HTTP request) for the OFF sent on a power transition.
    /// The OS does not wait longer than a few seconds for the handler.
    /// </summary>
    private static readonly TimeSpan _powerTransitionTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Pause between attempts of the OFF sent on a power transition.
    /// Fixed and short because <see cref="IdleDetectionOptions.RetryIntervalSeconds"/> is normally longer than the transition budget.
    /// </summary>
    private static readonly TimeSpan _transitionRetryPause = TimeSpan.FromSeconds(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_opts.TurnOnAtStartup)
        {
            await _stateLock.WaitAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await SendStateAsync(true, manual: false, restartCooldownOnOff: true, stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                _stateLock.Release();
            }
        }

        using var fastTimer = new PeriodicTimer(TimeSpan.FromSeconds(_opts.CheckIntervalSeconds));

        using var slowTimer = new PeriodicTimer(TimeSpan.FromSeconds(_opts.SlowCheckIntervalSeconds));

        // The resend is opt-in; PeriodicTimer rejects a non-positive period, so it must not be built when disabled
        using PeriodicTimer? resendTimer = _opts.PeriodicResendIntervalMinutes > 0 && _opts.PeriodicResendMode != PeriodicResendMode.None
            ? new PeriodicTimer(TimeSpan.FromMinutes(_opts.PeriodicResendIntervalMinutes))
            : null;

        using PeriodicTimer? retryTimer = _opts.RetryFailedSends
            ? new PeriodicTimer(TimeSpan.FromSeconds(_opts.RetryIntervalSeconds))
            : null;

        // Run the loops in parallel
        var loops = new List<Task>
        {
            RunFastCheckAsync(fastTimer, stoppingToken),
            RunSlowCheckAsync(slowTimer, stoppingToken),
        };
        if (resendTimer is not null)
            loops.Add(RunResendAsync(resendTimer, stoppingToken));
        if (retryTimer is not null)
            loops.Add(RunRetryAsync(retryTimer, stoppingToken));

        await Task.WhenAll(loops).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Stop the loops first so none of them holds the state lock during the final OFF
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await TurnOffForTransitionAsync("Stopping").ConfigureAwait(false);
    }

    /// <summary>
    /// Turns the light OFF for a power transition (sleep/hibernate, session ending, service stop).
    /// Sends within <see cref="_powerTransitionTimeout"/>, repeating a failed attempt when <see cref="IdleDetectionOptions.RetryFailedSends"/> is set,
    /// and is never cancelled by the host stopping token.
    /// Turning it OFF even below the idle threshold avoids leaving the light on when going to bed, for example.
    /// Idempotent: nothing is sent when the light is already OFF. The state is updated only when the API call succeeded.
    /// </summary>
    /// <param name="reason">What triggered the transition; used only for logging.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task TurnOffForTransitionAsync(string reason)
    {
        LogTransitionReceived(_logger, reason);

        // Ends a slow normal send first, so the lock is free within the budget
        CancelInFlight();

        using var cts = new CancellationTokenSource(_powerTransitionTimeout);
        try
        {
            await _stateLock.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LogTransitionLockTimeout(_logger, reason);
            return;
        }

        try
        {
            SupersedeInFlight();

            // A pending ON would turn the light back ON after the transition
            if (_pending is { State: true })
                _pending = null;

            if (_isLightOn)
            {
                LogTransitionTurningOff(_logger, reason);
                if (await SendTransitionOffAsync(cts.Token).ConfigureAwait(false))
                {
                    _pending = null;
                    _isLightOn = false;
                    _lightOffTick = Environment.TickCount64;
                }
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    /// <summary>
    /// Restarts the cooldown when resuming from sleep/hibernate.
    /// Right after resume, device reconnects and the like can cause false detections,
    /// so the light is turned ON only after real new input following the cooldown period.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task NotifyResumedAsync()
    {
        LogResumed(_logger);

        using var cts = new CancellationTokenSource(_powerTransitionTimeout);
        try
        {
            await _stateLock.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LogResumeLockTimeout(_logger);
            return;
        }

        try
        {
            _lightOffTick = Environment.TickCount64;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    /// <summary>
    /// Sets the light ON or OFF for a manual operation and keeps the shared state consistent with it.
    /// The state is updated only when the API call succeeded, and a failed call is retried when <see cref="IdleDetectionOptions.RetryFailedSends"/> is set. A manual OFF starts the cooldown like an idle-triggered OFF.
    /// </summary>
    /// <param name="state">The requested light state: <see langword="true"/> = ON, <see langword="false"/> = OFF.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task SetLightManuallyAsync(bool state, CancellationToken ct = default)
    {
        // A manual operation supersedes a send that is still in flight
        CancelInFlight();

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SupersedeInFlight();
            LogManualOperation(_logger, state);
            await SendStateAsync(state, manual: true, restartCooldownOnOff: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _stateLock.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Fast check loop. Quickly detects resumed activity and turns the light ON.
    /// </summary>
    /// <param name="timer">The <see cref="PeriodicTimer"/> for the fast check.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task RunFastCheckAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                TimeSpan idleTime = GetIdleTime();
                var threshold = TimeSpan.FromSeconds(_opts.ThresholdSeconds);

                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Turn the light ON if idle time is below the threshold and the light is OFF
                    if (_pending is null && _inFlight is null && idleTime < threshold && !_isLightOn)
                    {
                        if (!HasNewInputAfterCooldown(idleTime))
                        {
                            LogSuppressed(idleTime);
                        }
                        else
                        {
                            LogActivityDetectedFast(_logger, idleTime);
                            LogLastInputSource();
                            await SendStateAsync(true, manual: false, restartCooldownOnOff: true, ct).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    _stateLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // TaskCanceledException derives from OperationCanceledException, so one catch covers both
            LogFastCheckCancelled(_logger);
        }
    }

    /// <summary>
    /// Slow check loop. Detects the idle threshold being exceeded and resumed activity, and switches the light state.
    /// </summary>
    /// <param name="timer">The <see cref="PeriodicTimer"/> for the slow check.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task RunSlowCheckAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                TimeSpan idleTime = GetIdleTime();
                var threshold = TimeSpan.FromSeconds(_opts.ThresholdSeconds);

                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_pending is not null || _inFlight is not null)
                    {
                        // The retry loop owns delivery of the failed send, and a send in flight must finish first
                    }
                    else if (idleTime >= threshold && _isLightOn)
                    {
                        // Turn the light OFF if idle time is at or above the threshold and the light is ON
                        LogIdleThresholdExceeded(_logger, idleTime);
                        await SendStateAsync(false, manual: false, restartCooldownOnOff: true, ct).ConfigureAwait(false);
                    }
                    else if (idleTime < threshold && !_isLightOn)
                    {
                        // Turn the light ON if idle time is below the threshold and the light is OFF
                        if (!HasNewInputAfterCooldown(idleTime))
                        {
                            LogSuppressed(idleTime);
                        }
                        else
                        {
                            LogActivityDetectedSlow(_logger, idleTime);
                            LogLastInputSource();
                            await SendStateAsync(true, manual: false, restartCooldownOnOff: true, ct).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    _stateLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // TaskCanceledException derives from OperationCanceledException, so one catch covers both
            LogSlowCheckCancelled(_logger);
        }
    }

    /// <summary>
    /// Periodic re-assertion loop. Depending on <see cref="IdleDetectionOptions.PeriodicResendMode"/>, re-sends ON while active
    /// (so a light switched OFF outside the app comes back) and/or OFF while idle. While idle, ON is never sent, so a light switched ON outside the app is left alone.
    /// </summary>
    /// <param name="timer">The <see cref="PeriodicTimer"/> for the periodic resend.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task RunResendAsync(PeriodicTimer timer, CancellationToken ct)
    {
        var sendsOn = _opts.PeriodicResendMode is PeriodicResendMode.OnWhileActive or PeriodicResendMode.Both;
        var sendsOff = _opts.PeriodicResendMode is PeriodicResendMode.OffWhileIdle or PeriodicResendMode.Both;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_pending is null && _inFlight is null)
                    {
                        TimeSpan idleTime = GetIdleTime();
                        var active = idleTime < TimeSpan.FromSeconds(_opts.ThresholdSeconds);
                        if (active && sendsOn)
                        {
                            if (HasNewInputAfterCooldown(idleTime))
                            {
                                LogPeriodicResendOn(_logger);
                                await SendStateAsync(true, manual: false, restartCooldownOnOff: true, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                LogSuppressed(idleTime);
                            }
                        }
                        else if (active)
                        {
                            if (!_isLightOn)
                                LogPeriodicResendSkipped(_logger, idleTime);
                        }
                        else if (sendsOff && !_isLightOn)
                        {
                            LogPeriodicResend(_logger);
                            await SendStateAsync(false, manual: false, restartCooldownOnOff: false, ct).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    _stateLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // TaskCanceledException derives from OperationCanceledException, so one catch covers both
            LogResendCancelled(_logger);
        }
    }

    /// <summary>
    /// Retry loop. Delivers the pending failed send at <see cref="IdleDetectionOptions.RetryIntervalSeconds"/> until it succeeds.
    /// An automatic pending send that no longer matches the idle state is dropped instead of sent.
    /// </summary>
    /// <param name="timer">The <see cref="PeriodicTimer"/> for the retry.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task RunRetryAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_inFlight is null && _pending is { } pending)
                    {
                        var active = GetIdleTime() < TimeSpan.FromSeconds(_opts.ThresholdSeconds);
                        if (!pending.Manual && pending.State != active)
                        {
                            _pending = null;
                            LogRetryDropped(_logger, pending.State);
                        }
                        else
                        {
                            LogRetrying(_logger, pending.State);
                            if (await SendStateAsync(pending.State, pending.Manual, pending.RestartCooldownOnOff, ct).ConfigureAwait(false))
                                LogRetrySucceeded(_logger, pending.State);
                        }
                    }
                }
                finally
                {
                    _stateLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // TaskCanceledException derives from OperationCanceledException, so one catch covers both
            LogRetryCancelled(_logger);
        }
    }

    /// <summary>
    /// Sends the light state and, only if the API call succeeded, updates the state and the cooldown start.
    /// A failed call is recorded as the pending send when <see cref="IdleDetectionOptions.RetryFailedSends"/> is set.
    /// The lock is released while the request is in flight, so a transition can take it within its budget, and is held again on return, also when an exception is thrown.
    /// A send cancelled by a transition or a manual operation is superseded: it neither commits its result nor is retried, because the superseding operation owns the final state.
    /// A superseded ON leaves the light believed ON, because the request may have reached the device before it was cancelled.
    /// Call only while holding <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="state">The requested light state: <see langword="true"/> = ON, <see langword="false"/> = OFF.</param>
    /// <param name="manual">Whether a manual operation requested it.</param>
    /// <param name="restartCooldownOnOff">Whether a successful OFF restarts the cooldown; <see langword="false"/> keeps the existing cooldown start.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> if the API call succeeded and was not superseded.</returns>
    private async Task<bool> SendStateAsync(bool state, bool manual, bool restartCooldownOnOff, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flight = new InFlightSend(state, cts);
        _inFlight = flight;
        _stateLock.Release();

        var sent = false;
        var superseded = false;
        try
        {
            sent = await _lightControl.SetLightStateAsync(state, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Cancelled by a superseding operation, or an HttpClient timeout, which is a plain failure
        }
        finally
        {
            await _stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            var stillCurrent = ReferenceEquals(_inFlight, flight);
            var cancelledBySuperseder = cts.IsCancellationRequested && !ct.IsCancellationRequested;
            if (stillCurrent)
            {
                _inFlight = null;

                // The superseder may not have taken the lock yet and then cannot see this send; the cancelled ON may have reached the device
                if (cancelledBySuperseder && state)
                    _isLightOn = true;
            }

            superseded = !stillCurrent || cancelledBySuperseder;
        }

        if (superseded)
            return false;

        if (sent)
        {
            _pending = null;
            _isLightOn = state;
            if (state)
                _lightOffTick = null;
            else if (restartCooldownOnOff)
                _lightOffTick = Environment.TickCount64;
            return true;
        }

        if (_opts.RetryFailedSends)
        {
            _pending = new PendingSend(state, manual, restartCooldownOnOff);
            LogRetryScheduled(_logger, state, _opts.RetryIntervalSeconds);
        }

        return false;
    }

    /// <summary>
    /// Cancels the send in flight, if any, without taking <see cref="_stateLock"/>, so the lock is released promptly.
    /// Reads the field lock-free, which is safe because the field holds a reference to an immutable-identity object.
    /// </summary>
    private void CancelInFlight() => Volatile.Read(ref _inFlight)?.Cancel();

    /// <summary>
    /// Cancels the send in flight, if any, and clears it so the sender discards its result.
    /// A request that may have reached the device before the cancel leaves the light believed ON, so a following OFF is still sent.
    /// Call only while holding <see cref="_stateLock"/>.
    /// </summary>
    private void SupersedeInFlight()
    {
        InFlightSend? flight = _inFlight;
        if (flight is null)
            return;

        flight.Cancel();
        if (flight.State)
            _isLightOn = true;

        _inFlight = null;
    }

    /// <summary>
    /// Sends OFF for a power transition within the time carried by <paramref name="ct"/>.
    /// Repeats a failed attempt after a short pause when <see cref="IdleDetectionOptions.RetryFailedSends"/> is set.
    /// </summary>
    /// <param name="ct">The cancellation token that carries the time budget.</param>
    /// <returns><see langword="true"/> if an attempt succeeded before the budget ran out.</returns>
    private async Task<bool> SendTransitionOffAsync(CancellationToken ct)
    {
        while (!await _lightControl.SetLightStateOnceAsync(false, ct).ConfigureAwait(false))
        {
            if (!_opts.RetryFailedSends)
                return false;

            try
            {
                await Task.Delay(_transitionRetryPause, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            LogTransitionRetry(_logger);
        }

        return true;
    }

    /// <summary>
    /// Returns whether new input occurred after the cooldown ended. Used as the condition for allowing an ON transition.
    /// Always returns <see langword="false"/> during the cooldown. Even after the cooldown has ended,
    /// it returns <see langword="false"/> if the last input predates the cooldown end (e.g. a device reconnect around the time the light was turned OFF).
    /// Call only while holding <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="idleTime">The current idle time.</param>
    /// <returns><see langword="true"/> if new input occurred after the cooldown ended.</returns>
    private bool HasNewInputAfterCooldown(TimeSpan idleTime)
        => ActivityFilter.HasNewInputAfterCooldown(_lightOffTick, TimeSpan.FromSeconds(_opts.CooldownSeconds), Environment.TickCount64, idleTime);

    /// <summary>
    /// Logs that turning the light ON was suppressed, with the time left of the cooldown and the idle time.
    /// Call only while holding <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="idleTime">The current idle time.</param>
    private void LogSuppressed(TimeSpan idleTime)
    {
        var cooldownEndTick = (_lightOffTick ?? Environment.TickCount64) + (long)TimeSpan.FromSeconds(_opts.CooldownSeconds).TotalMilliseconds;
        var remaining = TimeSpan.FromMilliseconds(Math.Max(0, cooldownEndTick - Environment.TickCount64));
        LogOnSuppressed(_logger, remaining, idleTime);
    }

    /// <summary>
    /// Gets the idle time used for every decision. With <see cref="IdleDetectionOptions.IgnoreEmptyMouseInput"/> set, an idle-clock reset caused only by an empty mouse report is discounted;
    /// with <see cref="IdleDetectionOptions.IgnoreInjectedInput"/> set, so is one caused only by injected input.
    /// Takes no lock and reads no idle-state field.
    /// </summary>
    /// <returns>The idle time.</returns>
    private TimeSpan GetIdleTime()
    {
        if (!Win32.TryGetIdleTime(out TimeSpan systemIdle, out var errorCode))
        {
            // Fail toward ON, and skip the filters so they cannot turn the fake zero into a positive idle time
            if (Interlocked.Exchange(ref _idleQueryFailing, 1) == 0)
                LogIdleTimeQueryFailed(_logger, errorCode);

            return TimeSpan.Zero;
        }

        if (Interlocked.Exchange(ref _idleQueryFailing, 0) == 1)
            LogIdleTimeQueryRecovered(_logger);

        if (!_opts.IgnoreEmptyMouseInput && !_opts.IgnoreInjectedInput)
            return systemIdle;

        EffectiveIdleResult result = _inputSource.GetEffectiveIdleTime(systemIdle, _opts.IgnoreEmptyMouseInput, _opts.IgnoreInjectedInput);
        if (result.IgnoredEmptyTick != 0 && Interlocked.Exchange(ref _lastIgnoredLoggedTick, result.IgnoredEmptyTick) != result.IgnoredEmptyTick)
            LogEmptyMouseInputIgnored(_logger, systemIdle, result.Idle);

        if (result.IgnoredInjectedTick != 0 && Interlocked.Exchange(ref _lastIgnoredInjectedLoggedTick, result.IgnoredInjectedTick) != result.IgnoredInjectedTick)
            LogInjectedInputIgnored(_logger, systemIdle, result.Idle);

        return result.Idle;
    }

    /// <summary>
    /// Logs the most recent input source when <see cref="IdleDetectionOptions.LogInputSource"/> is set. Reads no idle-state field and sends nothing.
    /// The source can be newer than the input that first reset the idle timer (up to one check interval), hence the ages in the message.
    /// </summary>
    private void LogLastInputSource()
    {
        if (!_opts.LogInputSource)
            return;

        InputSourceSnapshot source = _inputSource.Snapshot();
        LogLastInputSource(_logger, source.DevicePath, source.DeviceType, source.RawAge, source.Injected, source.InjectedAge);
    }

    /// <summary>Logs the most recent input source (device, type and whether it was injected).</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "最後の入力元: Device={DevicePath}, Type={DeviceType}, RawAge={RawAge}, Injected={Injected}, InjectedAge={InjectedAge}")]
    private static partial void LogLastInputSource(ILogger<IdleDetectionService> logger, string devicePath, string deviceType, TimeSpan? rawAge, bool? injected, TimeSpan? injectedAge);

    /// <summary>Logs that the idle time could not be retrieved, so the machine is treated as active.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "アイドル時間を取得できませんでした（GetLastInputInfo の失敗）。操作中として扱います。ErrorCode={ErrorCode}")]
    private static partial void LogIdleTimeQueryFailed(ILogger<IdleDetectionService> logger, int errorCode);

    /// <summary>Logs that the idle time can be retrieved again after a failure.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "アイドル時間の取得が回復しました。")]
    private static partial void LogIdleTimeQueryRecovered(ILogger<IdleDetectionService> logger);

    /// <summary>Logs that an empty mouse report was ignored as activity.</summary>
    [LoggerMessage(Level = LogLevel.Debug, Message = "空のマウス入力を操作として扱いません。SystemIdleTime={SystemIdleTime}, EffectiveIdleTime={EffectiveIdleTime}")]
    private static partial void LogEmptyMouseInputIgnored(ILogger<IdleDetectionService> logger, TimeSpan systemIdleTime, TimeSpan effectiveIdleTime);

    /// <summary>Logs that injected input was ignored as activity.</summary>
    [LoggerMessage(Level = LogLevel.Debug, Message = "注入された入力を操作として扱いません。SystemIdleTime={SystemIdleTime}, EffectiveIdleTime={EffectiveIdleTime}")]
    private static partial void LogInjectedInputIgnored(ILogger<IdleDetectionService> logger, TimeSpan systemIdleTime, TimeSpan effectiveIdleTime);

    /// <summary>Logs that resumed activity was detected by the fast check.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "操作が検知されました（高頻度）。照明を ON にします。IdleTime={IdleTime}")]
    private static partial void LogActivityDetectedFast(ILogger<IdleDetectionService> logger, TimeSpan idleTime);

    /// <summary>Logs that the idle threshold was exceeded.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "アイドル閾値を超過しました。照明を OFF にします。IdleTime={IdleTime}")]
    private static partial void LogIdleThresholdExceeded(ILogger<IdleDetectionService> logger, TimeSpan idleTime);

    /// <summary>Logs that resumed activity was detected by the slow check.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "操作が検知されました（低頻度）。照明を ON にします。IdleTime={IdleTime}")]
    private static partial void LogActivityDetectedSlow(ILogger<IdleDetectionService> logger, TimeSpan idleTime);

    /// <summary>Logs that a periodic resend of OFF is being performed.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "定期再送: 照明を OFF で再送します。")]
    private static partial void LogPeriodicResend(ILogger<IdleDetectionService> logger);

    /// <summary>Logs that a periodic resend of ON is being performed.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "定期再送: 照明を ON で再送します。")]
    private static partial void LogPeriodicResendOn(ILogger<IdleDetectionService> logger);

    /// <summary>Logs that a failed send will be retried.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "照明状態の送信に失敗しました。{RetryIntervalSeconds} 秒間隔で再試行します。State={State}")]
    private static partial void LogRetryScheduled(ILogger<IdleDetectionService> logger, bool state, int retryIntervalSeconds);

    /// <summary>Logs that a failed send is being retried.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "送信に失敗した照明状態を再試行します。State={State}")]
    private static partial void LogRetrying(ILogger<IdleDetectionService> logger, bool state);

    /// <summary>Logs that a retried send succeeded.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "再試行により照明状態の送信に成功しました。State={State}")]
    private static partial void LogRetrySucceeded(ILogger<IdleDetectionService> logger, bool state);

    /// <summary>Logs that a pending send was dropped because it no longer matches the idle state.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "現在のアイドル状態と一致しないため、再試行を破棄します。State={State}")]
    private static partial void LogRetryDropped(ILogger<IdleDetectionService> logger, bool state);

    /// <summary>Logs that the OFF for a power transition failed and is attempted again within the time budget.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "電源遷移に伴う照明 OFF の送信に失敗しました。制限時間内に再試行します。")]
    private static partial void LogTransitionRetry(ILogger<IdleDetectionService> logger);

    /// <summary>Logs the cancellation of the retry loop.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "再試行ループがキャンセルされました（正常終了）。")]
    private static partial void LogRetryCancelled(ILogger<IdleDetectionService> logger);

    /// <summary>Logs that a manual ON/OFF operation is being performed.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "手動操作により照明を {State} にします。")]
    private static partial void LogManualOperation(ILogger<IdleDetectionService> logger, bool state);

    /// <summary>Logs that the periodic resend was skipped because of recent input activity.</summary>
    [LoggerMessage(Level = LogLevel.Debug, Message = "定期再送をスキップします（直近に操作があります）。IdleTime={IdleTime}")]
    private static partial void LogPeriodicResendSkipped(ILogger<IdleDetectionService> logger, TimeSpan idleTime);

    /// <summary>Logs the cancellation of the fast check loop.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "高頻度チェックループがキャンセルされました（正常終了）。")]
    private static partial void LogFastCheckCancelled(ILogger<IdleDetectionService> logger);

    /// <summary>Logs the cancellation of the slow check loop.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "低頻度チェックループがキャンセルされました（正常終了）。")]
    private static partial void LogSlowCheckCancelled(ILogger<IdleDetectionService> logger);

    /// <summary>Logs the cancellation of the periodic resend loop.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "定期再送ループがキャンセルされました（正常終了）。")]
    private static partial void LogResendCancelled(ILogger<IdleDetectionService> logger);

    /// <summary>Logs that turning the light ON was suppressed because of the cooldown or no new input after it.</summary>
    [LoggerMessage(Level = LogLevel.Debug, Message = "照明 ON を抑制します（クールダウン中またはクールダウン後の新規入力なし）。CooldownRemaining={CooldownRemaining}, IdleTime={IdleTime}")]
    private static partial void LogOnSuppressed(ILogger<IdleDetectionService> logger, TimeSpan cooldownRemaining, TimeSpan idleTime);

    /// <summary>Logs that a power transition (sleep/hibernate, session ending, service stop) was received.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "電源遷移を検知しました。Reason={Reason}")]
    private static partial void LogTransitionReceived(ILogger<IdleDetectionService> logger, string reason);

    /// <summary>Logs that the light is turned OFF because of a power transition.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "電源遷移に伴い照明を OFF にします。Reason={Reason}")]
    private static partial void LogTransitionTurningOff(ILogger<IdleDetectionService> logger, string reason);

    /// <summary>Logs that the state lock could not be acquired within the time budget, so no OFF was sent.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "状態ロックを制限時間内に取得できなかったため、照明の OFF を送信しませんでした。Reason={Reason}")]
    private static partial void LogTransitionLockTimeout(ILogger<IdleDetectionService> logger, string reason);

    /// <summary>Logs that the OS resumed from sleep/hibernate.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "OS がスリープ／休止状態から復帰しました。クールダウンを再開します。")]
    private static partial void LogResumed(ILogger<IdleDetectionService> logger);

    /// <summary>Logs that the state lock could not be acquired within the time budget, so the cooldown was not restarted.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "状態ロックを制限時間内に取得できなかったため、クールダウンを再開できませんでした。")]
    private static partial void LogResumeLockTimeout(ILogger<IdleDetectionService> logger);
}
