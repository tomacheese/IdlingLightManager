using System.Net;
using IdlingLightManager.Models;
using IdlingLightManager.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Tests;

public sealed class LightControlServiceTests
{
    private const string ExpectedBody = "{\"state\":true}";

    [Theory]
    [InlineData("http://host/api", "http://host/api/dev1")]
    [InlineData("http://host/api/", "http://host/api/dev1")]
    [InlineData("http://host", "http://host/dev1")]
    [InlineData("http://host/", "http://host/dev1")]
    public void BuildRequestUri_AppendsDeviceIdToBasePath(string apiBase, string expected)
        => Assert.Equal(new Uri(expected), LightControlService.BuildRequestUri(new Uri(apiBase), "dev1"));

    [Fact]
    public void BuildRequestUri_RelativeBase_ThrowsUriFormatException()
        => Assert.Throws<UriFormatException>(() => LightControlService.BuildRequestUri(new Uri("api/", UriKind.Relative), "dev1"));

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently, false)]
    [InlineData(HttpStatusCode.Found, false)]
    [InlineData(HttpStatusCode.SeeOther, false)]
    [InlineData(HttpStatusCode.TemporaryRedirect, false)]
    [InlineData(HttpStatusCode.PermanentRedirect, false)]
    [InlineData(HttpStatusCode.MovedPermanently, true)]
    [InlineData(HttpStatusCode.Found, true)]
    [InlineData(HttpStatusCode.SeeOther, true)]
    [InlineData(HttpStatusCode.TemporaryRedirect, true)]
    [InlineData(HttpStatusCode.PermanentRedirect, true)]
    public async Task Redirect_IsFollowedAsPostWithSameBodyAndAuthorization(HttpStatusCode status, bool singleAttempt)
    {
        using var harness = new Harness((n, _) => n == 1
            ? Redirect(status, "https://host/api/moved/dev1")
            : new HttpResponseMessage(HttpStatusCode.OK));

        var result = await harness.SendAsync(singleAttempt);

        Assert.True(result);
        Assert.Equal(2, harness.Requests.Count);
        Assert.Equal(new Uri("https://host/api/dev1"), harness.Requests[0].Uri);
        Assert.All(harness.Requests, r =>
        {
            Assert.Equal(HttpMethod.Post, r.Method);
            Assert.Equal(ExpectedBody, r.Body);
            Assert.Equal("Bearer token", r.Authorization);
        });
        Assert.Equal(new Uri("https://host/api/moved/dev1"), harness.Requests[1].Uri);
    }

    [Theory]
    [InlineData("moved/dev1", "https://host/api/moved/dev1")]
    [InlineData("/other/dev1", "https://host/other/dev1")]
    public async Task Redirect_RelativeLocation_IsResolvedAgainstRedirectedRequest(string location, string expected)
    {
        using var harness = new Harness((n, _) => n == 1
            ? Redirect(HttpStatusCode.Found, location)
            : new HttpResponseMessage(HttpStatusCode.OK));

        Assert.True(await harness.SendAsync(false));
        Assert.Equal(new Uri(expected), harness.Requests[1].Uri);
    }

    [Fact]
    public async Task Redirect_FiveRedirectsThenOk_Succeeds()
    {
        using var harness = new Harness((n, _) => n <= 5
            ? Redirect(HttpStatusCode.Found, $"https://host/api/hop{n}")
            : new HttpResponseMessage(HttpStatusCode.OK));

        Assert.True(await harness.SendAsync(false));
        Assert.Equal(6, harness.Requests.Count);
    }

    [Fact]
    public async Task Redirect_SixRedirects_FailsAfterSixRequests()
    {
        using var harness = new Harness((n, _) => Redirect(HttpStatusCode.Found, $"https://host/api/hop{n}"));

        Assert.False(await harness.SendAsync(false));
        Assert.Equal(6, harness.Requests.Count);
    }

    [Theory]
    [InlineData("ftp://host/x")]
    [InlineData("https://other/api/dev1")]
    [InlineData("https://host:8443/api/dev1")]
    [InlineData("http://host/api/dev1")]
    public async Task Redirect_CrossOriginOrNonHttpTarget_FailsWithoutFollowing(string location)
    {
        using var harness = new Harness((_, _) => Redirect(HttpStatusCode.Found, location));

        Assert.False(await harness.SendAsync(false));
        Assert.Single(harness.Requests);
    }

    [Fact]
    public async Task Redirect_WithoutLocation_FailsWithoutFollowing()
    {
        using var harness = new Harness((_, _) => new HttpResponseMessage(HttpStatusCode.Found));

        Assert.False(await harness.SendAsync(false));
        Assert.Single(harness.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.NotModified, false)]
    public async Task NonRedirectStatus_UsesSingleRequestAndStatusResult(HttpStatusCode status, bool expected)
    {
        using var harness = new Harness((_, _) => new HttpResponseMessage(status));

        Assert.Equal(expected, await harness.SendAsync(false));
        Assert.Single(harness.Requests);
    }

    [Fact]
    public async Task BaseUrlWithoutTrailingSlash_PostsUnderTheBasePath()
    {
        using var harness = new Harness((_, _) => new HttpResponseMessage(HttpStatusCode.OK), "https://host/api");

        Assert.True(await harness.SendAsync(false));
        Assert.Equal(new Uri("https://host/api/dev1"), harness.Requests[0].Uri);
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private sealed record Recorded(HttpMethod Method, Uri Uri, string? Authorization, string Body);

    private sealed class StubHandler(Func<int, Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Recorded> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add(new Recorded(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return respond(Requests.Count, request.RequestUri!);
        }
    }

    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Harness : IDisposable
    {
        private readonly StubHandler _handler;
        private readonly HttpClient _client;
        private readonly LightControlService _service;

        public Harness(Func<int, Uri, HttpResponseMessage> respond, string baseUrl = "https://host/api/")
        {
            _handler = new StubHandler(respond);
            _client = new HttpClient(_handler);
            _client.DefaultRequestHeaders.Authorization = new("Bearer", "token");
            IOptions<LightControlOptions> opts = Options.Create(new LightControlOptions
            {
                ApiBaseUrl = new Uri(baseUrl),
                DeviceId = "dev1",
                ApiToken = "token",
            });
            _service = new LightControlService(_client, new StubFactory(_client), opts, NullLogger<LightControlService>.Instance);
        }

        public List<Recorded> Requests => _handler.Requests;

        public Task<bool> SendAsync(bool singleAttempt)
            => singleAttempt
                ? _service.SetLightStateOnceAsync(true, CancellationToken.None)
                : _service.SetLightStateAsync(true);

        public void Dispose()
        {
            _client.Dispose();
            _handler.Dispose();
        }
    }
}
