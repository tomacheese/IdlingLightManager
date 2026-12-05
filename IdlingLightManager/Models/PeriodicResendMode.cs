namespace IdlingLightManager.Models;

/// <summary>
/// Policy for the periodic re-assertion of the light state.
/// </summary>
internal enum PeriodicResendMode
{
    /// <summary>At each interval, send ON if the most recent input is within the idle threshold. Nothing is sent while idle.</summary>
    OnWhileActive,

    /// <summary>At each interval, send OFF if the light is believed OFF and the idle threshold has passed.</summary>
    OffWhileIdle,

    /// <summary>Apply both <see cref="OnWhileActive"/> and <see cref="OffWhileIdle"/>.</summary>
    Both,

    /// <summary>No periodic re-assertion.</summary>
    None,
}
