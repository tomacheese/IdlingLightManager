using System.Net.Http.Headers;
using IdlingLightManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Services;

/// <summary>
/// Registration of the HTTP clients used by <see cref="LightControlService"/>.
/// </summary>
internal static class LightControlClientRegistration
{
    /// <summary>
    /// Registers the light control HTTP clients: the typed client with the standard resilience handler, and the single-attempt transition client.
    /// Automatic redirects are disabled on both because <see cref="LightControlService"/> follows them itself as POST.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection AddLightControlClients(this IServiceCollection services)
    {
        // Inject HttpClient via IHttpClientFactory for socket reuse and DNS refresh.
        services.AddHttpClient<LightControlService>(ConfigureLightClient)
            .ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler)
            .AddStandardResilienceHandler();

        // No resilience handler: power transitions allow a single bounded attempt only.
        services.AddHttpClient(LightControlService.TransitionClientName, ConfigureLightClient)
            .ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);

        return services;
    }

    /// <summary>Applies the bearer token shared by both clients.</summary>
    /// <param name="sp">The service provider.</param>
    /// <param name="client">The client to configure.</param>
    private static void ConfigureLightClient(IServiceProvider sp, HttpClient client)
    {
        LightControlOptions opts = sp.GetRequiredService<IOptions<LightControlOptions>>().Value;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", opts.ApiToken);
    }

    /// <summary>Creates the primary handler that returns redirect responses instead of following them.</summary>
    /// <returns>The primary handler.</returns>
    private static SocketsHttpHandler CreatePrimaryHandler()
        => new() { AllowAutoRedirect = false };
}
