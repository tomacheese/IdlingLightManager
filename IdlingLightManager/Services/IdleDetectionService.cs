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
    /// Time at which the light was turned OFF; the start of the cooldown window.
    /// Access only while holding <see cref="_stateLock"/>.
    /// </summary>
    private DateTime? _lightOffAt;

    /// <summary>
    /// Time budget (lock wait plus HTTP request) for the OFF sent on a power transition.
    /// The OS does not wait longer than a few seconds for the handler.
    /// </summary>
    private static readonly TimeSpan _powerTransitionTimeout = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _lightControl.SetLightStateAsync(true, stoppingToken).ConfigureAwait(false);

        using var fastTimer = new PeriodicTimer(TimeSpan.FromSeconds(_opts.CheckIntervalSeconds));

        using var slowTimer = new PeriodicTimer(TimeSpan.FromSeconds(_opts.SlowCheckIntervalSeconds));

        // The resend is opt-in; PeriodicTimer rejects a non-positive period, so it must not be built when disabled
        using PeriodicTimer? resendTimer = _opts.PeriodicResendIntervalMinutes > 0
            ? new PeriodicTimer(TimeSpan.FromMinutes(_opts.PeriodicResendIntervalMinutes))
            : null;

        // Run the loops in parallel
        var loops = new List<Task>
        {
            RunFastCheckAsync(fastTimer, stoppingToken),
            RunSlowCheckAsync(slowTimer, stoppingToken),
        };
        if (resendTimer is not null)
            loops.Add(RunResendAsync(resendTimer, stoppingToken));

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
    /// Sends a single attempt bounded by <see cref="_powerTransitionTimeout"/> and is never cancelled by the host stopping token.
    /// Turning it OFF even below the idle threshold avoids leaving the light on when going to bed, for example.
    /// Idempotent: nothing is sent when the light is already OFF. The state is updated only when the API call succeeded.
    /// </summary>
    /// <param name="reason">What triggered the transition; used only for logging.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task TurnOffForTransitionAsync(string reason)
    {
        LogTransitionReceived(_logger, reason);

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
            if (_isLightOn)
            {
                LogTransitionTurningOff(_logger, reason);
                if (await _lightControl.SetLightStateOnceAsync(false, cts.Token).ConfigureAwait(false))
                {
                    _isLightOn = false;
                    _lightOffAt = DateTime.UtcNow;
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
            _lightOffAt = DateTime.UtcNow;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    /// <summary>
    /// Sets the light ON or OFF for a manual operation and keeps the shared state consistent with it.
    /// The state is updated only when the API call succeeded. A manual OFF starts the cooldown like an idle-triggered OFF.
    /// </summary>
    /// <param name="state">The requested light state: <see langword="true"/> = ON, <see langword="false"/> = OFF.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task SetLightManuallyAsync(bool state, CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LogManualOperation(_logger, state);
            if (await _lightControl.SetLightStateAsync(state, ct).ConfigureAwait(false))
            {
                _isLightOn = state;
                _lightOffAt = state ? null : DateTime.UtcNow;
            }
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
                TimeSpan idleTime = Win32.GetIdleTime();
                var threshold = TimeSpan.FromSeconds(_opts.ThresholdSeconds);

                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Turn the light ON if idle time is below the threshold and the light is OFF
                    if (idleTime < threshold && !_isLightOn)
                    {
                        if (!HasNewInputAfterCooldown(idleTime))
                        {
                            DateTime cooldownEnd = _lightOffAt!.Value + TimeSpan.FromSeconds(_opts.CooldownSeconds);
                            LogOnSuppressed(_logger, cooldownEnd, DateTime.UtcNow - idleTime);
                        }
                        else
                        {
                            LogActivityDetectedFast(_logger, idleTime);
                            LogLastInputSource();
                            if (await _lightControl.SetLightStateAsync(true, ct).ConfigureAwait(false))
                            {
                                _isLightOn = true;
                                _lightOffAt = null;
                            }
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
                TimeSpan idleTime = Win32.GetIdleTime();
                var threshold = TimeSpan.FromSeconds(_opts.ThresholdSeconds);

                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (idleTime >= threshold && _isLightOn)
                    {
                        // Turn the light OFF if idle time is at or above the threshold and the light is ON
                        LogIdleThresholdExceeded(_logger, idleTime);
                        await TurnOffLightAsync(ct).ConfigureAwait(false);
                    }
                    else if (idleTime < threshold && !_isLightOn)
                    {
                        // Turn the light ON if idle time is below the threshold and the light is OFF
                        if (!HasNewInputAfterCooldown(idleTime))
                        {
                            DateTime cooldownEnd = _lightOffAt!.Value + TimeSpan.FromSeconds(_opts.CooldownSeconds);
                            LogOnSuppressed(_logger, cooldownEnd, DateTime.UtcNow - idleTime);
                        }
                        else
                        {
                            LogActivityDetectedSlow(_logger, idleTime);
                            LogLastInputSource();
                            if (await _lightControl.SetLightStateAsync(true, ct).ConfigureAwait(false))
                            {
                                _isLightOn = true;
                                _lightOffAt = null;
                            }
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
    /// Periodic resend loop. Re-sends OFF in case the light was turned ON unintentionally while idle.
    /// </summary>
    /// <param name="timer">The <see cref="PeriodicTimer"/> for the periodic resend.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task RunResendAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!_isLightOn)
                    {
                        TimeSpan idleTime = Win32.GetIdleTime();
                        if (idleTime < TimeSpan.FromSeconds(_opts.ThresholdSeconds))
                        {
                            LogPeriodicResendSkipped(_logger, idleTime);
                        }
                        else
                        {
                            LogPeriodicResend(_logger);
                            await _lightControl.SetLightStateAsync(false, ct).ConfigureAwait(false);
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
    /// Turns the light OFF and, only if the API call succeeded, updates the state and the cooldown start.
    /// Call only while holding <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task TurnOffLightAsync(CancellationToken ct)
    {
        if (await _lightControl.SetLightStateAsync(false, ct).ConfigureAwait(false))
        {
            _isLightOn = false;
            _lightOffAt = DateTime.UtcNow;
        }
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
    {
        if (!_lightOffAt.HasValue) return true;
        DateTime cooldownEnd = _lightOffAt.Value + TimeSpan.FromSeconds(_opts.CooldownSeconds);
        DateTime lastInputAt = DateTime.UtcNow - idleTime;
        return lastInputAt > cooldownEnd;
    }

    /// <summary>
    /// Logs the most recent input source. Reads no idle-state field and sends nothing.
    /// The source can be newer than the input that first reset the idle timer (up to one check interval), hence the ages in the message.
    /// </summary>
    private void LogLastInputSource()
    {
        InputSourceSnapshot source = _inputSource.Snapshot();
        LogLastInputSource(_logger, source.DevicePath, source.DeviceType, source.RawAge, source.Injected, source.InjectedAge);
    }

    /// <summary>Logs the most recent input source (device, type and whether it was injected).</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "最後の入力元: Device={DevicePath}, Type={DeviceType}, RawAge={RawAge}, Injected={Injected}, InjectedAge={InjectedAge}")]
    private static partial void LogLastInputSource(ILogger<IdleDetectionService> logger, string devicePath, string deviceType, TimeSpan? rawAge, bool? injected, TimeSpan? injectedAge);

    /// <summary>Logs that resumed activity was detected by the fast check.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "操作が検知されました（高頻度）。照明を ON にします。IdleTime={IdleTime}")]
    private static partial void LogActivityDetectedFast(ILogger<IdleDetectionService> logger, TimeSpan idleTime);

    /// <summary>Logs that the idle threshold was exceeded.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "アイドル閾値を超過しました。照明を OFF にします。IdleTime={IdleTime}")]
    private static partial void LogIdleThresholdExceeded(ILogger<IdleDetectionService> logger, TimeSpan idleTime);

    /// <summary>Logs that resumed activity was detected by the slow check.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "操作が検知されました（低頻度）。照明を ON にします。IdleTime={IdleTime}")]
    private static partial void LogActivityDetectedSlow(ILogger<IdleDetectionService> logger, TimeSpan idleTime);

    /// <summary>Logs that a periodic resend is being performed.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "定期再送: 照明を OFF で再送します。")]
    private static partial void LogPeriodicResend(ILogger<IdleDetectionService> logger);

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
    [LoggerMessage(Level = LogLevel.Debug, Message = "照明 ON を抑制します（クールダウン中またはクールダウン後の新規入力なし）。CooldownEnd={CooldownEnd}, LastInputAt={LastInputAt}")]
    private static partial void LogOnSuppressed(ILogger<IdleDetectionService> logger, DateTime cooldownEnd, DateTime lastInputAt);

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
