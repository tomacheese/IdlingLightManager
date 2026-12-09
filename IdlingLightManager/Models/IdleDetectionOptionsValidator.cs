using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Models;

/// <summary>
/// Validates <see cref="IdleDetectionOptions"/> at startup. Invalid values are rejected, never clamped.
/// </summary>
[SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated by dependency injection.")]
internal sealed class IdleDetectionOptionsValidator : IValidateOptions<IdleDetectionOptions>
{
    /// <summary>Upper bound in seconds shared by every seconds-valued option (1 day).</summary>
    internal const int MaxSeconds = 86400;

    /// <summary>Upper bound in minutes of <see cref="IdleDetectionOptions.PeriodicResendIntervalMinutes"/> (7 days).</summary>
    internal const int MaxResendMinutes = 10080;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, IdleDetectionOptions options)
    {
        List<string> failures = [];
        CheckRange(failures, nameof(options.ThresholdSeconds), options.ThresholdSeconds, 1, MaxSeconds);
        CheckRange(failures, nameof(options.CheckIntervalSeconds), options.CheckIntervalSeconds, 1, MaxSeconds);
        CheckRange(failures, nameof(options.SlowCheckIntervalSeconds), options.SlowCheckIntervalSeconds, 1, MaxSeconds);
        CheckRange(failures, nameof(options.PeriodicResendIntervalMinutes), options.PeriodicResendIntervalMinutes, 0, MaxResendMinutes);
        CheckRange(failures, nameof(options.CooldownSeconds), options.CooldownSeconds, 0, MaxSeconds);
        CheckRange(failures, nameof(options.RetryIntervalSeconds), options.RetryIntervalSeconds, 1, MaxSeconds);

        if (!Enum.IsDefined(options.PeriodicResendMode))
        {
            failures.Add($"IdleDetection:{nameof(options.PeriodicResendMode)} は定義済みの名前にしてください (現在の値: {options.PeriodicResendMode})");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// Adds a failure when <paramref name="value"/> is outside <paramref name="min"/> to <paramref name="max"/> inclusive.
    /// </summary>
    /// <param name="failures">The list the failure is added to.</param>
    /// <param name="option">The option name.</param>
    /// <param name="value">The configured value.</param>
    /// <param name="min">The smallest accepted value.</param>
    /// <param name="max">The largest accepted value.</param>
    private static void CheckRange(List<string> failures, string option, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            failures.Add($"IdleDetection:{option} は {min} 以上 {max} 以下にしてください (現在の値: {value})");
        }
    }
}
