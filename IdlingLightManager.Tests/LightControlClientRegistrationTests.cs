using IdlingLightManager.Models;
using IdlingLightManager.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Tests;

public class LightControlClientRegistrationTests
{
    [Theory]
    [InlineData("LightControlService")]
    [InlineData(LightControlService.TransitionClientName)]
    public void AddLightControlClients_DisablesAutomaticRedirect(string clientName)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(Options.Create(new LightControlOptions
        {
            ApiBaseUrl = new Uri("https://host/api/"),
            DeviceId = "dev1",
            ApiToken = "token",
        }));
        services.AddLightControlClients();
        using ServiceProvider provider = services.BuildServiceProvider();

        HttpMessageHandler handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(clientName);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }
}
