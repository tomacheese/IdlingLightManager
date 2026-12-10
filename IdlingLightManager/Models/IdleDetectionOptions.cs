using System.Diagnostics.CodeAnalysis;

namespace IdlingLightManager.Models;

/// <summary>
/// Options for idle detection.
/// </summary>
[SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated by configuration binding.")]
internal sealed class IdleDetectionOptions
{
    /// <summary>Idle threshold in seconds. The light is turned OFF once idle time reaches it.</summary>
    public int ThresholdSeconds { get; init; } = 300;

    /// <summary>Fast check interval in seconds. Keeps the response to resumed activity quick.</summary>
    public int CheckIntervalSeconds { get; init; } = 5;

    /// <summary>Slow check interval in seconds. Used to detect that the idle threshold was exceeded.</summary>
    public int SlowCheckIntervalSeconds { get; init; } = 30;

    /// <summary>
    /// Interval in minutes of the periodic re-assertion, shared by every <see cref="PeriodicResendMode"/>.
    /// A value of 0 or less disables the re-assertion regardless of the mode.
    /// </summary>
    public int PeriodicResendIntervalMinutes { get; init; }

    /// <summary>What the periodic re-assertion sends at each interval.</summary>
    public PeriodicResendMode PeriodicResendMode { get; init; } = PeriodicResendMode.OnWhileActive;

    /// <summary>
    /// Cooldown in seconds after turning the light OFF during which ON is suppressed, to avoid false detections such as wireless device reconnects.
    /// A value of 0 disables the cooldown window; ON still requires input newer than the OFF.
    /// </summary>
    public int CooldownSeconds { get; init; } = 60;

    /// <summary>Whether ON is sent when the service starts.</summary>
    public bool TurnOnAtStartup { get; init; } = true;

    /// <summary>Whether OFF is sent when the system suspends.</summary>
    public bool TurnOffOnSuspend { get; init; } = true;

    /// <summary>
    /// Whether OFF is sent when the OS announces that the session ends (shutdown or sign-out).
    /// Only that path is gated: the OFF sent while the host stops at application exit always runs.
    /// </summary>
    public bool TurnOffOnSessionEnding { get; init; } = true;

    /// <summary>Whether the input source device and injected flag are logged when activity turns the light ON.</summary>
    public bool LogInputSource { get; init; } = true;

    /// <summary>
    /// Whether an empty mouse report (no movement, no buttons) is ignored as activity.
    /// Some receivers emit such reports while idle, and the system counts them as input; <see langword="false"/> restores that behavior.
    /// </summary>
    public bool IgnoreEmptyMouseInput { get; init; } = true;

    /// <summary>
    /// Whether input injected by software (the injected flag of the low-level keyboard and mouse hooks) is ignored as activity.
    /// Remote-control, macro and keep-awake tools generate such input while nobody is at the desk; <see langword="false"/> restores counting it as activity.
    /// </summary>
    public bool IgnoreInjectedInput { get; init; } = true;

    /// <summary>
    /// Whether a failed send is retried at <see cref="RetryIntervalSeconds"/> until it succeeds.
    /// An automatic send that no longer matches the idle state is dropped, and the OFF on a power transition is retried only within its time budget.
    /// </summary>
    public bool RetryFailedSends { get; init; } = true;

    /// <summary>Interval in seconds between retries of a failed send.</summary>
    public int RetryIntervalSeconds { get; init; } = 30;
}
