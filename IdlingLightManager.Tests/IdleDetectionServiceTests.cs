using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using IdlingLightManager.Models;
using IdlingLightManager.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Tests;

public sealed class IdleDetectionServiceTests
{
    private const string OnBody = "{\"state\":true}";

    private const string OffBody = "{\"state\":false}";

    private static readonly TimeSpan WithinBudget = TimeSpan.FromSeconds(4.5);

    [Fact]
    public async Task Transition_WhileStartupSendIsInFlight_SendsOffWithinBudget()
    {
        using var rig = Rig.Create(Hang, turnOnAtStartup: true);
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.Normal.WaitForCountAsync(1);

        var stopwatch = Stopwatch.StartNew();
        await rig.Service.TurnOffForTransitionAsync("test");
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < WithinBudget, $"The transition took {stopwatch.Elapsed}.");
        Assert.Equal([OffBody], rig.Transition.Bodies);

        await rig.Service.TurnOffForTransitionAsync("test again");
        Assert.Equal([OffBody], rig.Transition.Bodies);
    }

    [Fact]
    public async Task Transition_SupersedingManualOnFromKnownOffState_StillSendsOff()
    {
        using var rig = Rig.Create(HangOnOnly);
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.Service.SetLightManuallyAsync(false);
        var manualOn = Task.Run(() => rig.Service.SetLightManuallyAsync(true));
        await rig.Normal.WaitForCountAsync(2);

        var stopwatch = Stopwatch.StartNew();
        await rig.Service.TurnOffForTransitionAsync("test");
        stopwatch.Stop();
        await manualOn.WaitAsync(WithinBudget);

        Assert.True(stopwatch.Elapsed < WithinBudget, $"The transition took {stopwatch.Elapsed}.");
        Assert.Equal([OffBody], rig.Transition.Bodies);
    }

    [Fact]
    public async Task Transition_SupersedingSend_LeavesNoPendingRetry()
    {
        using var rig = Rig.Create(HangOnOnly, retryFailedSends: true);
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.Service.SetLightManuallyAsync(false);
        var manualOn = Task.Run(() => rig.Service.SetLightManuallyAsync(true));
        await rig.Normal.WaitForCountAsync(2);

        await rig.Service.TurnOffForTransitionAsync("test");
        await manualOn.WaitAsync(WithinBudget);
        await Task.Delay(TimeSpan.FromSeconds(2.5));

        Assert.Equal([OffBody, OnBody], rig.Normal.Bodies);
    }

    [Fact]
    public async Task Transition_LateSuccessOfSupersededSend_DoesNotChangeState()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = Rig.Create(async (request, _) =>
        {
            // Ignores cancellation so the superseded ON completes successfully after the transition
            var body = await request.Content!.ReadAsStringAsync(CancellationToken.None);
            if (body == OnBody)
                await gate.Task;

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.Service.SetLightManuallyAsync(false);
        var manualOn = Task.Run(() => rig.Service.SetLightManuallyAsync(true));
        await rig.Normal.WaitForCountAsync(2);

        await rig.Service.TurnOffForTransitionAsync("test");
        gate.SetResult();
        await manualOn.WaitAsync(WithinBudget);
        await rig.Service.TurnOffForTransitionAsync("test again");

        Assert.Equal([OffBody], rig.Transition.Bodies);
    }

    [Fact]
    public async Task ManualSend_HttpClientTimeout_IsRetriedInsteadOfEscaping()
    {
        var calls = 0;
        using var rig = Rig.Create(
            (_, _) => Interlocked.Increment(ref calls) == 1
                ? throw new TaskCanceledException("HttpClient.Timeout")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)),
            retryFailedSends: true);
        await rig.Service.StartAsync(CancellationToken.None);

        await rig.Service.SetLightManuallyAsync(true);
        await rig.Normal.WaitForCountAsync(2);

        Assert.Equal([OnBody, OnBody], rig.Normal.Bodies);
    }

    private static async Task<HttpResponseMessage> Hang(HttpRequestMessage request, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> HangOnOnly(HttpRequestMessage request, CancellationToken ct)
    {
        var body = await request.Content!.ReadAsStringAsync(ct);
        if (body == OnBody)
            await Task.Delay(Timeout.Infinite, ct);

        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _bodies = new();

        public IReadOnlyCollection<string> Bodies => _bodies;

        public async Task WaitForCountAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (_bodies.Count < count)
                await Task.Delay(10, timeout.Token);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _bodies.Enqueue(await request.Content!.ReadAsStringAsync(CancellationToken.None));
            return await respond(request, cancellationToken);
        }
    }

    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Rig : IDisposable
    {
        private Rig(StubHandler normal, StubHandler transition, IdleDetectionService service)
        {
            Normal = normal;
            Transition = transition;
            Service = service;
        }

        public StubHandler Normal { get; }

        public StubHandler Transition { get; }

        public IdleDetectionService Service { get; }

        public static Rig Create(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> normalRespond,
            bool turnOnAtStartup = false,
            bool retryFailedSends = false)
        {
            var normal = new StubHandler(normalRespond);
            var transition = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
            var baseAddress = new Uri("http://localhost/api/");
            var light = new LightControlService(
                new HttpClient(normal) { BaseAddress = baseAddress },
                new StubFactory(new HttpClient(transition) { BaseAddress = baseAddress }),
                Options.Create(new LightControlOptions { ApiBaseUrl = baseAddress, DeviceId = "device", ApiToken = "token" }),
                NullLogger<LightControlService>.Instance);
            var options = new IdleDetectionOptions
            {
                TurnOnAtStartup = turnOnAtStartup,
                CheckIntervalSeconds = 3600,
                SlowCheckIntervalSeconds = 3600,
                RetryFailedSends = retryFailedSends,
                RetryIntervalSeconds = 1,
            };
            var service = new IdleDetectionService(
                light,
                Options.Create(options),
                new InputSourceTracker(NullLogger<InputSourceTracker>.Instance),
                NullLogger<IdleDetectionService>.Instance);
            return new Rig(normal, transition, service);
        }

        public void Dispose() => Service.Dispose();
    }
}
