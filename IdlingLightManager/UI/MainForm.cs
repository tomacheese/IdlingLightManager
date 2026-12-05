using System.Diagnostics.CodeAnalysis;
using IdlingLightManager.Models;
using IdlingLightManager.Services;
using IdlingLightManager.UI.Sinks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.UI;

/// <summary>
/// Main form of the application. Provides the log view and light control buttons.
/// </summary>
[SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated by dependency injection.")]
internal sealed partial class MainForm : Form
{
    /// <summary>Sink that writes logs to the ListView.</summary>
    private readonly ListViewSink _listViewSink;

    /// <summary>Logger.</summary>
    private readonly ILogger<MainForm> _logger;

    /// <summary>Idle detection service that receives the power and session notifications.</summary>
    private readonly IdleDetectionService _idleDetectionService;

    /// <summary>Idle detection options that gate the OFF sent on suspend and session ending.</summary>
    private readonly IdleDetectionOptions _opts;

    /// <summary>Window message: power management event.</summary>
    private const int WmPowerBroadcast = 0x0218;

    /// <summary>Window message: the session is about to end (shutdown/logoff).</summary>
    private const int WmQueryEndSession = 0x0011;

    /// <summary>Window message: the session is ending.</summary>
    private const int WmEndSession = 0x0016;

    /// <summary><see cref="WmPowerBroadcast"/> event: the system is about to suspend.</summary>
    private const int PbtApmSuspend = 0x0004;

    /// <summary><see cref="WmPowerBroadcast"/> event: the system resumed (always sent on resume).</summary>
    private const int PbtApmResumeAutomatic = 0x0012;

    /// <summary>
    /// Initializes a new instance of the <see cref="MainForm"/> class.
    /// </summary>
    /// <param name="listViewSink">The sink that writes logs to the ListView.</param>
    /// <param name="idleDetectionService">The idle detection service that receives power and session notifications.</param>
    /// <param name="opts">The idle detection options.</param>
    /// <param name="logger">The logger.</param>
    public MainForm(
        ListViewSink listViewSink,
        IdleDetectionService idleDetectionService,
        IOptions<IdleDetectionOptions> opts,
        ILogger<MainForm> logger)
    {
        _listViewSink = listViewSink;
        _idleDetectionService = idleDetectionService;
        _opts = opts.Value;
        _logger = logger;

        InitializeComponent();
    }

    /// <summary>
    /// Receives power and session notifications on the UI thread and forwards them to the idle detection service.
    /// The handlers block until the OFF request completes or its time budget elapses, because the OS proceeds right after the message returns.
    /// </summary>
    /// <param name="m">The window message.</param>
    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WmPowerBroadcast when (int)m.WParam == PbtApmSuspend && _opts.TurnOffOnSuspend:
                RunBlocking(() => _idleDetectionService.TurnOffForTransitionAsync("Suspend"));
                break;

            case WmPowerBroadcast when (int)m.WParam == PbtApmResumeAutomatic:
                RunBlocking(_idleDetectionService.NotifyResumedAsync);
                break;

            case WmQueryEndSession when _opts.TurnOffOnSessionEnding:
                RunBlocking(() => _idleDetectionService.TurnOffForTransitionAsync("SessionEnding"));
                break;

            case WmEndSession when m.WParam != nint.Zero && _opts.TurnOffOnSessionEnding:
                RunBlocking(() => _idleDetectionService.TurnOffForTransitionAsync("SessionEnding"));
                break;

            default:
                break;
        }

        base.WndProc(ref m);
    }

    /// <summary>
    /// Runs an async action to completion on a thread-pool thread so the UI synchronization context is never captured.
    /// Exceptions are logged and never propagate into the message loop.
    /// </summary>
    /// <param name="action">The action to run.</param>
    private void RunBlocking(Func<Task> action)
    {
        try
        {
            Task.Run(action).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogTransitionError(_logger, ex);
        }
    }

    /// <summary>
    /// Sets the <see cref="ListViewSink"/> target when the form loads.
    /// </summary>
    /// <param name="sender">The event source.</param>
    /// <param name="e">The event data.</param>
    private void OnMainFormLoad(object? sender, EventArgs e) => _listViewSink.SetTarget(LogView);

    /// <summary>
    /// Turns the light ON when the PCStart button is clicked.
    /// </summary>
    /// <param name="sender">The event source.</param>
    /// <param name="e">The event data.</param>
    private void OnPcStartClick(object? sender, EventArgs e)
    {
        // Fire-and-forget; exceptions are logged
        Task.Run(async () =>
        {
            try
            {
                await _idleDetectionService.SetLightManuallyAsync(true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogPcStartError(_logger, ex);
            }
        });
    }

    /// <summary>
    /// Turns the light OFF when the PCStop button is clicked.
    /// </summary>
    /// <param name="sender">The event source.</param>
    /// <param name="e">The event data.</param>
    private void OnPcStopClick(object? sender, EventArgs e)
    {
        // Fire-and-forget; exceptions are logged
        Task.Run(async () =>
        {
            try
            {
                await _idleDetectionService.SetLightManuallyAsync(false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogPcStopError(_logger, ex);
            }
        });
    }

    /// <summary>
    /// Exits the application when the Exit button is clicked.
    /// </summary>
    /// <param name="sender">The event source.</param>
    /// <param name="e">The event data.</param>
    private void OnExitClick(object? sender, EventArgs e) => Application.Exit();

    /// <summary>
    /// Brings the form to the front when the tray menu "Open" item is clicked.
    /// </summary>
    /// <param name="sender">The event source.</param>
    /// <param name="e">The event data.</param>
    private void OnMenuItemOpenClick(object? sender, EventArgs e)
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>
    /// Brings the form to the front when the tray icon is double-clicked.
    /// </summary>
    /// <param name="sender">The event source.</param>
    /// <param name="e">The mouse event data.</param>
    private void OnNotifyIconMouseDoubleClick(object? sender, MouseEventArgs e)
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>
    /// Hides the form to the tray when it is minimized.
    /// </summary>
    /// <param name="sender">The event source.</param>
    /// <param name="e">The event data.</param>
    private void OnMainFormResize(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized)
            Hide();
    }

    /// <summary>
    /// Logs an error that occurred while handling a power or session notification.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Error, Message = "電源・セッション通知の処理中にエラーが発生しました。")]
    private static partial void LogTransitionError(ILogger<MainForm> logger, Exception exception);

    /// <summary>
    /// Logs an error that occurred while turning the light ON.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Error, Message = "照明の ON 操作中にエラーが発生しました。")]
    private static partial void LogPcStartError(ILogger<MainForm> logger, Exception exception);

    /// <summary>
    /// Logs an error that occurred while turning the light OFF.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Error, Message = "照明の OFF 操作中にエラーが発生しました。")]
    private static partial void LogPcStopError(ILogger<MainForm> logger, Exception exception);
}
