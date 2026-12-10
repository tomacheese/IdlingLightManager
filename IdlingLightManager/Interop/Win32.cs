using System.Runtime.InteropServices;

namespace IdlingLightManager.Interop;

/// <summary>
/// P/Invoke declarations and related structures for the Win32 API.
/// </summary>
#pragma warning disable CA1060 // Suppressed: this class is intentionally the Win32 interop container
internal static class Win32
{
    /// <summary>
    /// Win32 structure that holds the last mouse/keyboard input information.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct LASTINPUTINFO
    {
#pragma warning disable SA1307, IDE1006 // Field names are dictated by the Win32 API
        /// <summary>Size of the structure in bytes. Must be set with <c>Marshal.SizeOf</c> before the call.</summary>
        [MarshalAs(UnmanagedType.U4)]
        public uint cbSize;

        /// <summary><c>TickCount</c> (milliseconds) at the time of the last input.</summary>
        [MarshalAs(UnmanagedType.U4)]
        public uint dwTime;
#pragma warning restore SA1307, IDE1006
    }

    /// <summary>
    /// Retrieves the time of the last mouse/keyboard input.
    /// </summary>
    /// <param name="plii">Reference to the <see cref="LASTINPUTINFO"/> structure that receives the result.</param>
    /// <returns><c>true</c> on success; otherwise <c>false</c>.</returns>
    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>Window message: raw input arrived.</summary>
    internal const int WmInput = 0x00FF;

    /// <summary>Hook type: low-level keyboard hook.</summary>
    internal const int WhKeyboardLl = 13;

    /// <summary>Hook type: low-level mouse hook.</summary>
    internal const int WhMouseLl = 14;

    /// <summary>Raw input registration flag: receive input even while the window is not in the foreground.</summary>
    internal const uint RidevInputSink = 0x100;

    /// <summary><c>GetRawInputData</c> command: retrieve the raw input packet (header and data).</summary>
    internal const uint RidInput = 0x10000003;

    /// <summary><c>GetRawInputDeviceInfo</c> command: retrieve the device path.</summary>
    internal const uint RidiDeviceName = 0x20000007;

    /// <summary>Raw input device type: mouse.</summary>
    internal const uint RimTypeMouse = 0;

    /// <summary>Raw input device type: keyboard.</summary>
    internal const uint RimTypeKeyboard = 1;

    /// <summary>Keyboard hook flags: the event was injected (<c>LLKHF_INJECTED</c> or <c>LLKHF_LOWER_IL_INJECTED</c>).</summary>
    internal const int KeyboardInjectedMask = 0x10 | 0x02;

    /// <summary>Mouse hook flags: the event was injected (<c>LLMHF_INJECTED</c> or <c>LLMHF_LOWER_IL_INJECTED</c>).</summary>
    internal const int MouseInjectedMask = 0x01 | 0x02;

    /// <summary>Byte offset of <c>flags</c> in <c>KBDLLHOOKSTRUCT</c>.</summary>
    internal const int KeyboardHookFlagsOffset = 8;

    /// <summary>Byte offset of <c>flags</c> in <c>MSLLHOOKSTRUCT</c>.</summary>
    internal const int MouseHookFlagsOffset = 12;

    /// <summary>
    /// Callback of a low-level keyboard or mouse hook.
    /// </summary>
    /// <param name="nCode">The hook code; the event must be passed on without processing when negative.</param>
    /// <param name="wParam">The message identifier.</param>
    /// <param name="lParam">Pointer to the hook-specific event structure.</param>
    /// <returns>The result of <see cref="CallNextHookEx"/>.</returns>
    internal delegate nint LowLevelHookProc(int nCode, nint wParam, nint lParam);

    /// <summary>
    /// Win32 structure that selects a raw input device class to receive.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RAWINPUTDEVICE
    {
#pragma warning disable SA1307, IDE1006 // Field names are dictated by the Win32 API
        /// <summary>Top-level usage page of the device class.</summary>
        public ushort usUsagePage;

        /// <summary>Usage within the usage page.</summary>
        public ushort usUsage;

        /// <summary>Registration flags.</summary>
        public uint dwFlags;

        /// <summary>Window that receives the input.</summary>
        public nint hwndTarget;
#pragma warning restore SA1307, IDE1006
    }

    /// <summary>
    /// Win32 structure that identifies the device and type of a raw input event.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RAWINPUTHEADER
    {
#pragma warning disable SA1307, IDE1006 // Field names are dictated by the Win32 API
        /// <summary>Type of the device (<see cref="RimTypeMouse"/>, <see cref="RimTypeKeyboard"/> or HID).</summary>
        public uint dwType;

        /// <summary>Size in bytes of the whole input packet.</summary>
        public uint dwSize;

        /// <summary>Handle of the device that generated the input; can be zero.</summary>
        public nint hDevice;

        /// <summary>The <c>wParam</c> of the <c>WM_INPUT</c> message.</summary>
        public nint wParam;
#pragma warning restore SA1307, IDE1006
    }

    /// <summary>
    /// Win32 structure that holds the state of a raw mouse event.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RAWMOUSE
    {
#pragma warning disable SA1307, IDE1006 // Field names are dictated by the Win32 API
        /// <summary>Movement flags; bit 0 (<c>MOUSE_MOVE_ABSOLUTE</c>) means the movement values are coordinates, not deltas.</summary>
        public ushort usFlags;

        /// <summary>Padding that aligns the button union of the native structure to four bytes.</summary>
        public ushort reserved;

        /// <summary>Transition state of the buttons and the wheel flags; zero when no button or wheel changed.</summary>
        public ushort usButtonFlags;

        /// <summary>Wheel delta when <see cref="usButtonFlags"/> carries a wheel flag.</summary>
        public ushort usButtonData;

        /// <summary>Raw button state as reported by the device.</summary>
        public uint ulRawButtons;

        /// <summary>Horizontal movement, relative or absolute depending on <see cref="usFlags"/>.</summary>
        public int lLastX;

        /// <summary>Vertical movement, relative or absolute depending on <see cref="usFlags"/>.</summary>
        public int lLastY;

        /// <summary>Device-specific additional information.</summary>
        public uint ulExtraInformation;
#pragma warning restore SA1307, IDE1006
    }

    /// <summary>
    /// Raw input packet sized for a mouse event; a keyboard packet is shorter and fits into the same buffer.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RAWINPUTMOUSE
    {
#pragma warning disable SA1307, IDE1006 // Field names are dictated by the Win32 API
        /// <summary>Header that identifies the device and its type.</summary>
        public RAWINPUTHEADER header;

        /// <summary>Mouse data; meaningful only when <see cref="RAWINPUTHEADER.dwType"/> is <see cref="RimTypeMouse"/>.</summary>
        public RAWMOUSE mouse;
#pragma warning restore SA1307, IDE1006
    }

    /// <summary>
    /// Registers the raw input device classes the calling application wants to receive.
    /// </summary>
    /// <param name="pRawInputDevices">The device classes to register.</param>
    /// <param name="uiNumDevices">The number of entries in <paramref name="pRawInputDevices"/>.</param>
    /// <param name="cbSize">The size in bytes of one <see cref="RAWINPUTDEVICE"/>.</param>
    /// <returns><c>true</c> on success; otherwise <c>false</c>.</returns>
    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterRawInputDevices(
        [In] RAWINPUTDEVICE[] pRawInputDevices,
        uint uiNumDevices,
        uint cbSize);

    /// <summary>
    /// Retrieves a raw input event, the header followed by the mouse data when the event is a mouse event.
    /// </summary>
    /// <param name="hRawInput">The handle received in the <c>lParam</c> of <c>WM_INPUT</c>.</param>
    /// <param name="uiCommand">Must be <see cref="RidInput"/>.</param>
    /// <param name="pData">Receives the packet.</param>
    /// <param name="pcbSize">The size in bytes of <paramref name="pData"/>; receives the size of the packet on return.</param>
    /// <param name="cbSizeHeader">The size in bytes of <see cref="RAWINPUTHEADER"/>.</param>
    /// <returns>The number of bytes copied, or <c>(uint)-1</c> on failure.</returns>
    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint GetRawInputData(
        nint hRawInput,
        uint uiCommand,
        ref RAWINPUTMOUSE pData,
        ref uint pcbSize,
        uint cbSizeHeader);

    /// <summary>
    /// Retrieves information about a raw input device.
    /// </summary>
    /// <param name="hDevice">The device handle from <see cref="RAWINPUTHEADER"/>.</param>
    /// <param name="uiCommand">The data to retrieve, e.g. <see cref="RidiDeviceName"/>.</param>
    /// <param name="pData">Receives the data; <see langword="null"/> queries the required size.</param>
    /// <param name="pcbSize">The size of <paramref name="pData"/> in characters for <see cref="RidiDeviceName"/>.</param>
    /// <returns>The number of characters copied, or <c>(uint)-1</c> on failure.</returns>
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint GetRawInputDeviceInfoW(
        nint hDevice,
        uint uiCommand,
        [Out] char[]? pData,
        ref uint pcbSize);

    /// <summary>
    /// Installs a hook procedure into a hook chain.
    /// </summary>
    /// <param name="idHook">The hook type.</param>
    /// <param name="lpfn">The hook procedure; the caller must keep the delegate alive.</param>
    /// <param name="hMod">The module handle of the hook procedure.</param>
    /// <param name="dwThreadId">The thread to hook; zero for all threads.</param>
    /// <returns>The hook handle, or <see cref="nint.Zero"/> on failure.</returns>
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern nint SetWindowsHookExW(int idHook, LowLevelHookProc lpfn, nint hMod, uint dwThreadId);

    /// <summary>
    /// Passes a hook event on to the next hook in the chain.
    /// </summary>
    /// <param name="hhk">The current hook handle; ignored by the system.</param>
    /// <param name="nCode">The hook code.</param>
    /// <param name="wParam">The message identifier.</param>
    /// <param name="lParam">Pointer to the hook-specific event structure.</param>
    /// <returns>The result of the next hook.</returns>
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    /// <summary>
    /// Retrieves the module handle of the current executable.
    /// </summary>
    /// <param name="lpModuleName">Must be <see langword="null"/> to get the calling process executable.</param>
    /// <returns>The module handle, or <see cref="nint.Zero"/> on failure.</returns>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern nint GetModuleHandleW(string? lpModuleName);

    /// <summary>
    /// Gets the time elapsed since the last input.
    /// </summary>
    /// <param name="idle">The elapsed time since the last input, or <see cref="TimeSpan.Zero"/> if it could not be retrieved.</param>
    /// <param name="errorCode">The Win32 error code when the call failed; otherwise zero.</param>
    /// <returns><see langword="true"/> if the last input time was retrieved.</returns>
    internal static bool TryGetIdleTime(out TimeSpan idle, out int errorCode)
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
        {
            errorCode = Marshal.GetLastWin32Error();
            idle = TimeSpan.Zero;
            return false;
        }

        // The uint cast handles the 49.7-day TickCount wraparound correctly
        var elapsed = (uint)Environment.TickCount - info.dwTime;
        errorCode = 0;
        idle = TimeSpan.FromMilliseconds(elapsed);
        return true;
    }
}
#pragma warning restore CA1060
