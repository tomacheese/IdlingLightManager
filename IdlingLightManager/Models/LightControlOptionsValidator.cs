using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Models;

/// <summary>
/// Validates <see cref="LightControlOptions"/> at startup.
/// </summary>
[SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated by dependency injection.")]
internal sealed class LightControlOptionsValidator : IValidateOptions<LightControlOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, LightControlOptions options)
    {
        List<string> failures = [];

        // Credential values are never printed, only their absence is reported
        if (string.IsNullOrEmpty(options.DeviceId))
        {
            failures.Add($"LightControl:{nameof(options.DeviceId)} が未設定です");
        }

        if (string.IsNullOrEmpty(options.ApiToken))
        {
            failures.Add($"LightControl:{nameof(options.ApiToken)} が未設定です");
        }

        // Configuration binding assigns null when the configured value is an empty string
        Uri? url = options.ApiBaseUrl;
        if (url is null || !url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            failures.Add($"LightControl:{nameof(options.ApiBaseUrl)} は http または https の絶対 URL にしてください (現在の値: {(url is null ? "(未設定)" : Redact(url))})");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// Returns the URL text for a failure message with any userinfo (<c>user:password@</c>) removed.
    /// </summary>
    /// <param name="url">The configured URL.</param>
    /// <returns>The URL text that is safe to print.</returns>
    private static string Redact(Uri url)
        => url.IsAbsoluteUri
            ? url.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.SafeUnescaped)
            : url.OriginalString;
}
