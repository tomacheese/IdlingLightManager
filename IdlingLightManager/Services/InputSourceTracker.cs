using System.Runtime.InteropServices;
using IdlingLightManager.Interop;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdlingLightManager.Services;

/// <summary>
/// The latest known input source at the time <see cref="InputSourceTracker.Snapshot"/> was called.
/// </summary>
/// <param name="DevicePath">The device path of the latest raw input event, or a placeholder when none was seen.</param>
/// <param name="DeviceType">The type of that device (<c>Keyboard</c> or <c>Mouse</c>), or <c>Unknown</c>.</param>
/// <param name="RawAge">The time since the latest raw input event, or <see langword="null"/> when none was seen.</param>
/// <param name="Injected">Whether the latest hook event was injected, or <see langword="null"/> when none was seen.</param>
/// <param name="InjectedAge">The time since the latest hook event, or <see langword="null"/> when none was seen.</param>
internal readonly record struct InputSourceSnapshot(string DevicePath, string DeviceType, TimeSpan? RawAge, bool? Injected, TimeSpan? InjectedAge);

/// <summary>
/// The idle time with empty mouse reports and injected input discounted.
/// </summary>
/// <param name="Idle">The effective idle time; never smaller than the system idle time.</param>
/// <param name="IgnoredEmptyTick">The <see cref="Environment.TickCount64"/> of the empty mouse report that was discounted, or zero when it did not change the idle time.</param>
/// <param name="IgnoredInjectedTick">The <see cref="Environment.TickCount64"/> of the injected hook event that was discounted, or zero when it did not change the idle time.</param>
internal readonly record struct EffectiveIdleResult(TimeSpan Idle, long IgnoredEmptyTick, long IgnoredInjectedTick);

/// <summary>
/// Remembers where the most recent keyboard/mouse input came from, for diagnosing unexpected activity detection.
/// Raw Input identifies the device; low-level hooks tell whether the input was injected by software.
/// Everything runs on a dedicated thread, because the UI thread can block for seconds on power transitions and would stall system-wide input through the hooks.
/// The hook callbacks read only the flags field of the event and never inspect which key or position was involved.
/// </summary>
/// <param name="logger">The logger.</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated by dependency injection.")]
internal sealed partial class InputSourceTracker(ILogger<InputSourceTracker> logger) : IHostedService
{
    /// <summary>Device path shown when the device could not be resolved.</summary>
    private const string UnknownPath = "(unknown)";

    /// <summary>Device path shown when the input carried no device handle.</summary>
    private const string NoHandlePath = "(handle 0)";

    /// <summary>Size in bytes of <see cref="Win32.RAWINPUTHEADER"/>.</summary>
    private static readonly uint _headerSize = (uint)Marshal.SizeOf<Win32.RAWINPUTHEADER>();

    /// <summary>Size in bytes of the buffer that receives one raw input packet.</summary>
    private static readonly uint _packetSize = (uint)Marshal.SizeOf<Win32.RAWINPUTMOUSE>();

    /// <summary>Logger.</summary>
    private readonly ILogger<InputSourceTracker> _logger = logger;

    /// <summary>Device information keyed by device handle and device type. Touched only by the tracker thread.</summary>
    private readonly Dictionary<(nint Handle, uint Type), DeviceInfo> _deviceCache = [];

    /// <summary>Keyboard hook callback; held in a field so the delegate is not garbage collected.</summary>
    private Win32.LowLevelHookProc? _keyboardHookProc;

    /// <summary>Mouse hook callback; held in a field so the delegate is not garbage collected.</summary>
    private Win32.LowLevelHookProc? _mouseHookProc;

    /// <summary>Device of the most recent raw input event.</summary>
    private volatile DeviceInfo? _lastDevice;

    /// <summary><see cref="Environment.TickCount64"/> of the most recent raw input event; zero when none was received.</summary>
    private long _lastRawTick;

    /// <summary>Whether the most recent hook event was injected.</summary>
    private volatile bool _lastInjected;

    /// <summary><see cref="Environment.TickCount64"/> of the most recent hook event; zero when none was received.</summary>
    private long _lastHookTick;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> of the most recent keyboard or non-empty mouse event; the start time until one is received.
    /// Written only by the tracker thread.
    /// </summary>
    private long _lastRealTick;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> of the most recent empty mouse report; zero when none was received.
    /// Written only by the tracker thread.
    /// </summary>
    private long _lastEmptyTick;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> of the most recent non-injected hook event (keyboard or mouse); the start time until one is received.
    /// Written only by the tracker thread.
    /// </summary>
    private long _lastPhysicalTick;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> of the most recent injected hook event; zero when none was received.
    /// Written only by the tracker thread.
    /// </summary>
    private long _lastInjectedTick;

    /// <summary>
    /// Whether both low-level hooks were installed.
    /// With only one hook, physical input of the other kind is never seen, so injected input could not be told apart from it and is not discounted.
    /// </summary>
    private volatile bool _hooksInstalled;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var startTick = Environment.TickCount64;
        Volatile.Write(ref _lastRealTick, startTick);
        Volatile.Write(ref _lastPhysicalTick, startTick);
        var thread = new Thread(Run) { IsBackground = true, Name = "InputSourceTracker" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Returns the latest input source. Never blocks and never throws.
    /// Ages are measured at call time so a reader can tell a stale device from a fresh one.
    /// </summary>
    /// <returns>The latest known input source.</returns>
    public InputSourceSnapshot Snapshot()
    {
        var now = Environment.TickCount64;
        DeviceInfo? device = _lastDevice;
        var rawTick = Volatile.Read(ref _lastRawTick);
        var hookTick = Volatile.Read(ref _lastHookTick);
        return new InputSourceSnapshot(
            device?.Path ?? "(未受信)",
            device?.Type ?? "Unknown",
            rawTick == 0 ? null : TimeSpan.FromMilliseconds(now - rawTick),
            hookTick == 0 ? null : _lastInjected,
            hookTick == 0 ? null : TimeSpan.FromMilliseconds(now - hookTick));
    }

    /// <summary>
    /// Returns the idle time with empty mouse reports and injected input discounted. Never blocks and never throws.
    /// Each enabled filter is evaluated independently against <paramref name="systemIdle"/> and the larger result wins; chaining them would shift the system last-input time that each attribution check derives from its input.
    /// The tick fields are read as a non-atomic group; a concurrent event can make the answer one event stale until the next check.
    /// </summary>
    /// <param name="systemIdle">The idle time reported by the system.</param>
    /// <param name="ignoreEmptyMouse">Whether an idle-clock reset caused only by an empty mouse report is discounted.</param>
    /// <param name="ignoreInjected">Whether an idle-clock reset caused only by injected input is discounted; has no effect unless both hooks were installed.</param>
    /// <returns>The effective idle time and the events that were discounted, if any.</returns>
    public EffectiveIdleResult GetEffectiveIdleTime(TimeSpan systemIdle, bool ignoreEmptyMouse, bool ignoreInjected)
    {
        var now = Environment.TickCount64;
        TimeSpan emptyIdle = systemIdle;
        var lastEmptyTick = 0L;
        if (ignoreEmptyMouse)
        {
            lastEmptyTick = Volatile.Read(ref _lastEmptyTick);
            emptyIdle = ActivityFilter.EffectiveIdle(now, systemIdle, Volatile.Read(ref _lastRealTick), lastEmptyTick, ActivityFilter.AttributionTolerance);
        }

        TimeSpan injectedIdle = systemIdle;
        var lastInjectedTick = 0L;
        if (ignoreInjected && _hooksInstalled)
        {
            lastInjectedTick = Volatile.Read(ref _lastInjectedTick);
            injectedIdle = ActivityFilter.EffectiveIdleIgnoringInjected(now, systemIdle, Volatile.Read(ref _lastPhysicalTick), lastInjectedTick, ActivityFilter.AttributionTolerance);
        }

        return new EffectiveIdleResult(
            emptyIdle > injectedIdle ? emptyIdle : injectedIdle,
            emptyIdle > systemIdle ? lastEmptyTick : 0,
            injectedIdle > systemIdle ? lastInjectedTick : 0);
    }

    /// <summary>
    /// Thread body: creates the raw input window, installs the hooks and pumps messages for the lifetime of the process.
    /// The OS removes the hooks and the registration at process exit.
    /// </summary>
    private void Run()
    {
        try
        {
            _keyboardHookProc = KeyboardHook;
            _mouseHookProc = MouseHook;

            var window = new InputWindow(this);
            window.CreateHandle(new CreateParams());

            RegisterRawInput(window.Handle);
            var keyboardInstalled = InstallHook(Win32.WhKeyboardLl, _keyboardHookProc, "Keyboard");
            var mouseInstalled = InstallHook(Win32.WhMouseLl, _mouseHookProc, "Mouse");
            _hooksInstalled = keyboardInstalled && mouseInstalled;

            Application.Run();
        }
        catch (Exception ex)
        {
            LogSetupFailed(_logger, ex);
        }
    }

    /// <summary>
    /// Registers the keyboard and the mouse for raw input, delivered even while the application is not in the foreground.
    /// </summary>
    /// <param name="hwnd">The window that receives <c>WM_INPUT</c>.</param>
    private void RegisterRawInput(nint hwnd)
    {
        Win32.RAWINPUTDEVICE[] devices =
        [
            new() { usUsagePage = 0x01, usUsage = 0x06, dwFlags = Win32.RidevInputSink, hwndTarget = hwnd },
            new() { usUsagePage = 0x01, usUsage = 0x02, dwFlags = Win32.RidevInputSink, hwndTarget = hwnd },
        ];

        if (!Win32.RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<Win32.RAWINPUTDEVICE>()))
            LogRawInputFailed(_logger, Marshal.GetLastPInvokeError());
    }

    /// <summary>
    /// Installs a low-level hook for all threads; a failure is logged and the tracker continues without it.
    /// </summary>
    /// <param name="hookType">The hook type.</param>
    /// <param name="proc">The hook callback.</param>
    /// <param name="name">The hook name used for logging.</param>
    /// <returns><see langword="true"/> if the hook was installed.</returns>
    private bool InstallHook(int hookType, Win32.LowLevelHookProc proc, string name)
    {
        if (Win32.SetWindowsHookExW(hookType, proc, Win32.GetModuleHandleW(null), 0) != nint.Zero)
            return true;

        LogHookFailed(_logger, name, Marshal.GetLastPInvokeError());
        return false;
    }

    /// <summary>
    /// Keyboard hook callback.
    /// </summary>
    /// <param name="nCode">The hook code.</param>
    /// <param name="wParam">The message identifier.</param>
    /// <param name="lParam">Pointer to the <c>KBDLLHOOKSTRUCT</c>.</param>
    /// <returns>The result of the next hook.</returns>
    private nint KeyboardHook(int nCode, nint wParam, nint lParam)
        => OnHook(nCode, wParam, lParam, Win32.KeyboardHookFlagsOffset, Win32.KeyboardInjectedMask);

    /// <summary>
    /// Mouse hook callback.
    /// </summary>
    /// <param name="nCode">The hook code.</param>
    /// <param name="wParam">The message identifier.</param>
    /// <param name="lParam">Pointer to the <c>MSLLHOOKSTRUCT</c>.</param>
    /// <returns>The result of the next hook.</returns>
    private nint MouseHook(int nCode, nint wParam, nint lParam)
        => OnHook(nCode, wParam, lParam, Win32.MouseHookFlagsOffset, Win32.MouseInjectedMask);

    /// <summary>
    /// Records whether a hook event was injected and passes the event on.
    /// Runs on every key and pointer event system-wide, so it only reads the flags and stores a few values; it neither blocks nor logs.
    /// </summary>
    /// <param name="nCode">The hook code; negative values must be passed on without processing.</param>
    /// <param name="wParam">The message identifier.</param>
    /// <param name="lParam">Pointer to the hook event structure.</param>
    /// <param name="flagsOffset">Byte offset of the <c>flags</c> field in the event structure.</param>
    /// <param name="injectedMask">Bits of <c>flags</c> that mean the event was injected.</param>
    /// <returns>The result of the next hook.</returns>
    private nint OnHook(int nCode, nint wParam, nint lParam, int flagsOffset, int injectedMask)
    {
        if (nCode >= 0)
        {
            var injected = (Marshal.ReadInt32(lParam, flagsOffset) & injectedMask) != 0;
            var now = Environment.TickCount64;
            _lastInjected = injected;
            Volatile.Write(ref _lastHookTick, now);
            Volatile.Write(ref injected ? ref _lastInjectedTick : ref _lastPhysicalTick, now);
        }

        return Win32.CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    /// <summary>
    /// Handles one <c>WM_INPUT</c> message: stores the device of the event and the time it was received,
    /// and records whether the event was real input or an empty mouse report.
    /// A packet that cannot be read counts as real input, so a failure never hides activity.
    /// </summary>
    /// <param name="hRawInput">The raw input handle from the message <c>lParam</c>.</param>
    private void OnRawInput(nint hRawInput)
    {
        var packet = new Win32.RAWINPUTMOUSE();
        var size = _packetSize;
        if (Win32.GetRawInputData(hRawInput, Win32.RidInput, ref packet, ref size, _headerSize) == uint.MaxValue)
        {
            Volatile.Write(ref _lastRealTick, Environment.TickCount64);
            return;
        }

        Win32.RAWINPUTHEADER header = packet.header;
        (nint, uint) key = (header.hDevice, header.dwType);
        if (!_deviceCache.TryGetValue(key, out DeviceInfo? device))
        {
            device = new DeviceInfo(ResolveDevicePath(header.hDevice), GetTypeName(header.dwType));
            _deviceCache[key] = device;
        }

        _lastDevice = device;
        var now = Environment.TickCount64;
        Volatile.Write(ref _lastRawTick, now);

        Win32.RAWMOUSE mouse = packet.mouse;
        if (header.dwType == Win32.RimTypeMouse && ActivityFilter.IsEmptyMouseReport(mouse.usFlags, mouse.usButtonFlags, mouse.lLastX, mouse.lLastY))
            Volatile.Write(ref _lastEmptyTick, now);
        else
            Volatile.Write(ref _lastRealTick, now);
    }

    /// <summary>
    /// Resolves the device path of a raw input device handle.
    /// </summary>
    /// <param name="hDevice">The device handle; zero when the event carried none.</param>
    /// <returns>The device path, or a placeholder when it could not be resolved.</returns>
    private static string ResolveDevicePath(nint hDevice)
    {
        if (hDevice == nint.Zero)
            return NoHandlePath;

        uint chars = 0;
        if (Win32.GetRawInputDeviceInfoW(hDevice, Win32.RidiDeviceName, null, ref chars) != 0 || chars == 0)
            return UnknownPath;

        var buffer = new char[chars];
        var copied = Win32.GetRawInputDeviceInfoW(hDevice, Win32.RidiDeviceName, buffer, ref chars);
        return copied is uint.MaxValue or 0
            ? UnknownPath
            : new string(buffer, 0, (int)Math.Min(copied, (uint)buffer.Length)).TrimEnd('\0');
    }

    /// <summary>
    /// Maps a raw input device type to its display name.
    /// </summary>
    /// <param name="type">The <c>dwType</c> of the raw input header.</param>
    /// <returns>The device type name.</returns>
    private static string GetTypeName(uint type) => type switch
    {
        Win32.RimTypeKeyboard => "Keyboard",
        Win32.RimTypeMouse => "Mouse",
        _ => "Unknown",
    };

    /// <summary>Logs that registering for raw input failed.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "Raw Input の登録に失敗しました。入力元のデバイスは記録されません。Win32Error={ErrorCode}")]
    private static partial void LogRawInputFailed(ILogger<InputSourceTracker> logger, int errorCode);

    /// <summary>Logs that installing a low-level hook failed.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "低レベルフックの設置に失敗しました。入力の注入有無は記録されません。Hook={Hook}, Win32Error={ErrorCode}")]
    private static partial void LogHookFailed(ILogger<InputSourceTracker> logger, string hook, int errorCode);

    /// <summary>Logs that the tracker thread failed during setup.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "入力元トラッカーの初期化に失敗しました。入力元は記録されません。")]
    private static partial void LogSetupFailed(ILogger<InputSourceTracker> logger, Exception exception);

    /// <summary>Information about one input device.</summary>
    /// <param name="Path">The device path.</param>
    /// <param name="Type">The device type name.</param>
    private sealed record DeviceInfo(string Path, string Type);

    /// <summary>Hidden window that receives <c>WM_INPUT</c> for the tracker.</summary>
    /// <param name="owner">The tracker that handles the messages.</param>
    private sealed class InputWindow(InputSourceTracker owner) : NativeWindow
    {
        /// <inheritdoc />
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WmInput)
                owner.OnRawInput(m.LParam);

            base.WndProc(ref m);
        }
    }
}
