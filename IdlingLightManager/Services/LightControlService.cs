using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using System.Text.Json;
using IdlingLightManager.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace IdlingLightManager.Services;

/// <summary>
/// Service that turns the light ON/OFF through the IoT API.
/// </summary>
/// <param name="http">The HTTP client used to send light control requests (goes through the resilience handler).</param>
/// <param name="httpFactory">The factory used to create the single-attempt client for power transitions.</param>
/// <param name="opts">The light control options.</param>
/// <param name="logger">The logger.</param>
[SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated by dependency injection.")]
internal sealed partial class LightControlService(
    HttpClient http,
    IHttpClientFactory httpFactory,
    IOptions<LightControlOptions> opts,
    ILogger<LightControlService> logger)
{
    /// <summary>Name of the HTTP client that has no resilience handler (single attempt, used on power transitions).</summary>
    public const string TransitionClientName = "LightControlTransition";

    /// <summary>Maximum number of redirects followed for one send.</summary>
    private const int MaxRedirects = 5;

    /// <summary>HTTP client.</summary>
    private readonly HttpClient _http = http;

    /// <summary>HTTP client factory.</summary>
    private readonly IHttpClientFactory _httpFactory = httpFactory;

    /// <summary>Light control options.</summary>
    private readonly IOptions<LightControlOptions> _opts = opts;

    /// <summary>Logger.</summary>
    private readonly ILogger<LightControlService> _logger = logger;

    /// <summary>
    /// Sets the light state.
    /// </summary>
    /// <param name="state"><c>true</c> to turn ON, <c>false</c> to turn OFF.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><c>true</c> if the API answered with a 2xx status; <c>false</c> if the request failed or returned a non-2xx status.</returns>
    public Task<bool> SetLightStateAsync(bool state, CancellationToken ct = default)
        => SendAsync(_http, state, ct);

    /// <summary>
    /// Sets the light state with a single attempt that bypasses the resilience handler (no retries).
    /// Intended for power transitions, where the OS does not wait for retries; the caller bounds the time via <paramref name="ct"/>.
    /// </summary>
    /// <param name="state"><c>true</c> to turn ON, <c>false</c> to turn OFF.</param>
    /// <param name="ct">The cancellation token that carries the time budget.</param>
    /// <returns><c>true</c> if the API answered with a 2xx status; <c>false</c> if the request failed, timed out or returned a non-2xx status.</returns>
    public async Task<bool> SetLightStateOnceAsync(bool state, CancellationToken ct)
    {
        // The factory owns the pooled handler lifetime, so the client is not disposed here
        HttpClient client = _httpFactory.CreateClient(TransitionClientName);
        try
        {
            return await SendAsync(client, state, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The time budget ran out before the API answered
            LogSendTimedOut(_logger, _opts.Value.DeviceId, state);
            return false;
        }
    }

    /// <summary>
    /// Sends the light state with the given client.
    /// </summary>
    /// <param name="client">The HTTP client to send with.</param>
    /// <param name="state"><c>true</c> to turn ON, <c>false</c> to turn OFF.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><c>true</c> if the API answered with a 2xx status; otherwise <c>false</c>.</returns>
    private async Task<bool> SendAsync(HttpClient client, bool state, CancellationToken ct)
    {
        var deviceId = _opts.Value.DeviceId;

        var payload = JsonSerializer.Serialize(new { state });

        LogSendingLightState(_logger, deviceId, state);

        try
        {
            Uri requestUri = BuildRequestUri(_opts.Value.ApiBaseUrl, deviceId);

            // Redirects are followed here as POST because the HTTP stack would turn them into GET
            for (var redirects = 0; ; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
                using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);

                if (!IsRedirect(response.StatusCode))
                {
                    // Log the response status code and body
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        LogLightStateSent(_logger, (int)response.StatusCode, body);
                        return true;
                    }

                    LogHttpResponseError(_logger, (int)response.StatusCode, body);
                    return false;
                }

                var failure = GetRedirectFailure(response, requestUri, redirects, out Uri? target);
                if (failure is not null)
                {
                    LogRedirectFailed(_logger, (int)response.StatusCode, redirects, DescribeUri(requestUri), failure);
                    return false;
                }

                LogRedirectFollowed(_logger, (int)response.StatusCode, DescribeUri(target!));
                requestUri = target!;
            }
        }
        catch (HttpRequestException ex)
        {
            // HTTP errors are logged but not rethrown, so a transient device failure does not crash the tray app
            LogHttpError(_logger, ex, deviceId, state);
            return false;
        }
        catch (UriFormatException ex)
        {
            // An invalid DeviceId URI is logged but not rethrown
            LogUriFormatError(_logger, ex, deviceId);
            return false;
        }
        catch (ExecutionRejectedException ex)
        {
            // Timeouts and other resilience-pipeline rejections must not escape, or the monitoring loops stop
            LogResilienceRejected(_logger, ex, deviceId, state);
            return false;
        }
    }

    /// <summary>
    /// Builds the absolute request URI, ending the API base path with a slash so <paramref name="deviceId"/> is appended instead of replacing the last segment.
    /// </summary>
    /// <param name="apiBaseUrl">The absolute base URL of the IoT API.</param>
    /// <param name="deviceId">The device ID, resolved relative to the base URL.</param>
    /// <returns>The absolute request URI.</returns>
    /// <exception cref="UriFormatException"><paramref name="apiBaseUrl"/> is not an absolute URI, or the combined URI is invalid.</exception>
    internal static Uri BuildRequestUri(Uri apiBaseUrl, string deviceId)
    {
        if (!apiBaseUrl.IsAbsoluteUri)
        {
            throw new UriFormatException($"ApiBaseUrl must be an absolute URI: {apiBaseUrl}");
        }

        var builder = new UriBuilder(apiBaseUrl);
        if (!builder.Path.EndsWith('/'))
        {
            builder.Path += "/";
        }

        return new Uri(builder.Uri, new Uri(deviceId, UriKind.Relative));
    }

    /// <summary>Determines whether the status code is a redirect that is followed.</summary>
    /// <param name="statusCode">The response status code.</param>
    /// <returns><c>true</c> for 301, 302, 303, 307 and 308.</returns>
    private static bool IsRedirect(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    /// <summary>
    /// Resolves the redirect target and checks that it may be followed.
    /// The target must be same-origin so the bearer token is never sent to another host.
    /// </summary>
    /// <param name="response">The redirect response.</param>
    /// <param name="requestUri">The URI of the request that was redirected.</param>
    /// <param name="redirects">The number of redirects already followed.</param>
    /// <param name="target">The resolved target when the redirect may be followed; otherwise <c>null</c>.</param>
    /// <returns>The reason the redirect cannot be followed, or <c>null</c> when it can.</returns>
    private static string? GetRedirectFailure(HttpResponseMessage response, Uri requestUri, int redirects, out Uri? target)
    {
        target = null;
        if (redirects >= MaxRedirects)
        {
            return "redirect limit exceeded";
        }

        if (!response.Headers.TryGetValues("Location", out IEnumerable<string>? values)
            || !Uri.TryCreate(requestUri, values.FirstOrDefault(), out Uri? resolved))
        {
            return "missing or invalid Location";
        }

        if (!string.Equals(resolved.Scheme, requestUri.Scheme, StringComparison.Ordinal)
            || !string.Equals(resolved.Host, requestUri.Host, StringComparison.OrdinalIgnoreCase)
            || resolved.Port != requestUri.Port)
        {
            return "cross-origin Location";
        }

        target = resolved;
        return null;
    }

    /// <summary>Formats a URI for logging without user info, query string or fragment.</summary>
    /// <param name="uri">The URI to format.</param>
    /// <returns>The scheme, authority and path of the URI.</returns>
    private static string DescribeUri(Uri uri)
        => uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);

    /// <summary>Logs that a redirect is being followed.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "リダイレクトを追従します: StatusCode={StatusCode}, Target={Target}")]
    private static partial void LogRedirectFollowed(ILogger<LightControlService> logger, int statusCode, string target);

    /// <summary>Logs that a redirect cannot be followed and the send is treated as failed.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "リダイレクトを追従できないため送信を失敗として扱います: StatusCode={StatusCode}, Redirects={Redirects}, Url={Url}, Reason={Reason}")]
    private static partial void LogRedirectFailed(ILogger<LightControlService> logger, int statusCode, int redirects, string url, string reason);

    /// <summary>Logs that sending the light state is starting.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "照明状態を送信します: DeviceId={DeviceId}, State={State}")]
    private static partial void LogSendingLightState(ILogger<LightControlService> logger, string deviceId, bool state);

    /// <summary>Logs that the light state was sent.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "照明状態の送信が完了しました: StatusCode={StatusCode}, Body={Body}")]
    private static partial void LogLightStateSent(ILogger<LightControlService> logger, int statusCode, string body);

    /// <summary>Logs that sending the light state returned an error response.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "照明状態の送信がエラーレスポンスを返しました: StatusCode={StatusCode}, Body={Body}")]
    private static partial void LogHttpResponseError(ILogger<LightControlService> logger, int statusCode, string body);

    /// <summary>Logs an HTTP error that occurred while sending the light state.</summary>
    [LoggerMessage(Level = LogLevel.Error, Message = "照明状態の送信中に HTTP エラーが発生しました: DeviceId={DeviceId}, State={State}")]
    private static partial void LogHttpError(ILogger<LightControlService> logger, Exception exception, string deviceId, bool state);

    /// <summary>Logs a request rejected by the resilience pipeline (for example a timeout) while sending the light state.</summary>
    [LoggerMessage(Level = LogLevel.Error, Message = "照明状態の送信がタイムアウトまたは回復性パイプラインにより拒否されました: DeviceId={DeviceId}, State={State}")]
    private static partial void LogResilienceRejected(ILogger<LightControlService> logger, Exception exception, string deviceId, bool state);

    /// <summary>Logs that the single-attempt send ran out of its time budget.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "照明状態の送信が制限時間内に完了しませんでした: DeviceId={DeviceId}, State={State}")]
    private static partial void LogSendTimedOut(ILogger<LightControlService> logger, string deviceId, bool state);

    /// <summary>Logs an invalid DeviceId URI format.</summary>
    [LoggerMessage(Level = LogLevel.Error, Message = "DeviceId の URI 形式が不正です: DeviceId={DeviceId}")]
    private static partial void LogUriFormatError(ILogger<LightControlService> logger, Exception exception, string deviceId);
}
