using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using PluginBuilder.Authentication;
using PluginBuilder.Controllers.Logic;
using PluginBuilder.DataModels;
using PluginBuilder.Services;
using PluginBuilder.Util.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace PluginBuilder.Tests.PublicTests;

public class RateLimitTests(ITestOutputHelper logs) : UnitTestBase(logs)
{
    private const string PluginUpdatesEndpoint = "/api/v1/plugins/updates";
    private const string AuthPolicyHeader = "X-Test-Policy-At-Authentication";

    [Theory]
    [InlineData("/public/plugins", "GET")]
    [InlineData("/api/v1/plugins", "GET")]
    [InlineData("/api/v1/plugins/directory/test-slug", "GET")]
    [InlineData("/public/plugins/any-slug", "GET")]
    [InlineData("/api/v1/plugins/test-identifier", "GET")]
    [InlineData("/api/v1/plugins/test-slug/versions/1.0.0", "GET")]
    [InlineData("/api/v1/plugins/test-slug/versions/1.0.0/download", "GET")]
    [InlineData(PluginUpdatesEndpoint, "POST")]
    [InlineData("/register", "POST")]
    public async Task Endpoint_Returns429WhenRateLimitExceeded(string url, string method)
    {
        var (tester, client) = await SetupRateLimitedTester();
        await using var _ = tester;

        for (var i = 0; i < 2; i++)
        {
            var response = await SendRequest(client, url, method);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        var blockedResponse = await SendRequest(client, url, method);
        Assert.Equal(HttpStatusCode.TooManyRequests, blockedResponse.StatusCode);
    }

    [Theory]
    [InlineData(Policies.ForgotPasswordRateLimit, 60)]
    [InlineData(Policies.PasswordResetRateLimit, 12)]
    [InlineData(Policies.LoginRateLimit, 12)]
    [InlineData(Policies.TwoFactorRateLimit, 12)]
    public void AuthenticationLimits_ReplenishOneTokenPerPeriod(string policy, int refillSeconds)
    {
        var limit = Assert.Single(Policies.GetAuthRateLimits(), item => item.Name == policy).Options;
        Assert.Equal(1, limit.TokensPerPeriod);
        Assert.Equal(TimeSpan.FromSeconds(refillSeconds), limit.ReplenishmentPeriod);
    }

    [Fact]
    public void BuildCreateLimit_AllowsFiveRequestsWithOneTokenRefilledPerSecondAndNoQueue()
    {
        var limit = Policies.GetBuildCreateRateLimit();
        Assert.Equal(5, limit.TokenLimit);
        Assert.Equal(1, limit.TokensPerPeriod);
        Assert.Equal(TimeSpan.FromSeconds(1), limit.ReplenishmentPeriod);
        Assert.Equal(0, limit.QueueLimit);
    }

    [Fact]
    public async Task PasswordLoginAndResetSteps_HaveIndependentLimitsPerIp()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();
        using var client = HttpTestHelpers.CreateBrowser(tester);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var token = HttpTestHelpers.AntiforgeryToken(await client.GetStringAsync("/login"));

        async Task<HttpResponseMessage> Post(string path)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = "unknown@example.com",
                ["__RequestVerificationToken"] = token
            });
            return await client.PostAsync(path, form);
        }

        var limits = new[] { ("/forgotpassword", 3), ("/passwordreset", 5), ("/login", 5) };
        foreach (var (path, burst) in limits)
        {
            for (var i = 0; i < burst; i++)
            {
                using var allowed = await Post(path);
                Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            }
            using var blocked = await Post(path);
            await AssertRateLimitHtml(blocked);
        }

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/login")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/public/plugins")).StatusCode);

        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.10");
        foreach (var (path, _) in limits)
        {
            using var allowed = await Post(path);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    [Theory]
    [InlineData("/api/v1/plugins", "text/html", false)]
    [InlineData("/api/v1/plugins", "application/json", false)]
    [InlineData("/public/plugins", "application/json", false)]
    [InlineData("/public/plugins", "*/*", false)]
    [InlineData("/public/plugins", "text/html;q=0, text/*, application/json;q=0.1", false)]
    [InlineData("/public/plugins", "application/json, text/html;q=0.1", false)]
    [InlineData("/public/plugins", "application/*, text/html;q=0.1", false)]
    [InlineData("/public/plugins", "text/html;q=0.1, */*;q=0.9", false)]
    [InlineData("/public/plugins", "text/*;q=0.8, application/json;q=0.1, */*;q=0.05", true)]
    [InlineData("/public/plugins", null, false)]
    public async Task RateLimitedRequests_ReturnExpectedFormat(string path, string? accept, bool expectHtml)
    {
        var (tester, client) = await SetupRateLimitedTester(permitLimit: 1);
        await using var _ = tester;
        using var allowed = await client.GetAsync("/public/plugins");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (accept is not null)
            request.Headers.Accept.ParseAdd(accept);
        using var blocked = await client.SendAsync(request);
        if (expectHtml)
            await AssertRateLimitHtml(blocked);
        else
            await AssertRateLimitJson(blocked);
    }

    [Fact]
    public async Task RateLimitedBtcMapsSubmit_ReturnsJsonEvenWhenHtmlIsRequested()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();
        using var client = tester.CreateHttpClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");

        // Missing the required name keeps the request in local validation.
        Task<HttpResponseMessage> Submit() =>
            client.PostAsync("/apis/btcmaps/v1/submit", new StringContent("{}", Encoding.UTF8, "application/json"));

        for (var i = 0; i < 3; i++)
        {
            using var invalid = await Submit();
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var blocked = await Submit();
        await AssertRateLimitJson(blocked);
    }

    [Fact]
    public async Task BuildCreationRateLimit_RejectsBeforeAuthenticationAndSharesQuotaAcrossSlugsAndCredentials()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        tester.ConfigureServices = services => services.PostConfigure<AuthenticationOptions>(options =>
            options.SchemeMap[PluginBuilderAuthenticationSchemes.BasicAuth].HandlerType =
                typeof(RecordingBasicAuthenticationHandler));
        await tester.Start();

        async Task<HttpStatusCode> Send(int i, string method = "POST", string? ip = null)
        {
            using var client = tester.CreateHttpClient();
            if (i % 2 == 0)
                client.SetBasicAuth($"user-{i}", "fixture");
            else
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Bearer", $"{PublisherTokenAuthenticationHandler.Prefix}{i:x64}");
            if (ip is not null)
                client.DefaultRequestHeaders.Add("X-Forwarded-For", ip);

            using var response = await SendRequest(client, $"/api/v1/plugins/fixture-{i}/builds", method);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var policy = Assert.Single(response.Headers.GetValues(AuthPolicyHeader));
                Assert.Equal(method == "POST" ? Policies.BuildCreateRateLimit : "none", policy);
            }
            else
            {
                await AssertRateLimitJson(response);
                Assert.False(response.Headers.Contains(AuthPolicyHeader));
            }
            return response.StatusCode;
        }

        // Each scheme sends exactly one burst. Separate quotas would admit every request.
        const int burst = 5;
        var statuses = await Task.WhenAll(Enumerable.Range(0, 2 * burst).Select(i => Send(i)));
        Assert.True(statuses.Count(s => s == HttpStatusCode.Unauthorized) >= burst);
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);

        Assert.Equal(HttpStatusCode.Unauthorized, await Send(0, "GET"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(0, ip: "192.0.2.10"));
    }

    private sealed class RecordingBasicAuthenticationHandler(
        IOptionsMonitor<PluginBuilderAuthenticationOptions> options, ILoggerFactory logger)
        : AuthenticationHandler<PluginBuilderAuthenticationOptions>(options, logger, UrlEncoder.Default)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var policy = Context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>();
            Response.Headers.Append(AuthPolicyHeader, policy?.PolicyName ?? "none");
            return Task.FromResult(AuthenticateResult.Fail("Fixture credentials rejected."));
        }
    }

    private static async Task AssertRateLimitHtml(HttpResponseMessage blocked)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal("text/html", blocked.Content.Headers.ContentType?.MediaType);
        Assert.Contains("429 - Too Many Requests", await blocked.Content.ReadAsStringAsync());
    }

    private static async Task AssertRateLimitJson(HttpResponseMessage blocked)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal("application/json", blocked.Content.Headers.ContentType?.MediaType);
        var body = JObject.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Equal(JTokenType.String, body["code"]?.Type);
        Assert.Equal("429", body.Value<string>("code"));
        Assert.Equal("Too many requests. Please try again later.", body.Value<string>("message"));
    }

    [Fact]
    public async Task RateLimitWindow_ResetsAfterExpiry()
    {
        var (tester, client) = await SetupRateLimitedTester(permitLimit: 2, windowSeconds: 2);
        await using var _ = tester;

        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.BadRequest,
                (await SendRequest(client, PluginUpdatesEndpoint, "POST")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await SendRequest(client, PluginUpdatesEndpoint, "POST")).StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendRequest(client, PluginUpdatesEndpoint, "POST")).StatusCode);
    }

    [Fact]
    public async Task PublicEndpoints_ShareRateLimitWithoutBlockingLogin()
    {
        var (tester, client) = await SetupRateLimitedTester();
        await using var _ = tester;

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/public/plugins")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/plugins")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/public/plugins")).StatusCode);

        using var browser = HttpTestHelpers.CreateBrowser(tester);
        await tester.CreateFakeUserAsync("user@example.com", "test-password");
        await HttpTestHelpers.LogIn(browser, "user@example.com", "test-password");
    }

    [Fact]
    public async Task NonRateLimitedEndpoint_NotAffectedByLimit()
    {
        var (tester, client) = await SetupRateLimitedTester();
        await using var _ = tester;

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/login")).StatusCode);
    }

    private async Task<(ServerTester tester, HttpClient client)> SetupRateLimitedTester(int permitLimit = 2, int windowSeconds = 60)
    {
        var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();

        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await conn.SettingsSetAsync(SettingsKeys.RateLimitPermitLimit, permitLimit.ToString());
        await conn.SettingsSetAsync(SettingsKeys.RateLimitWindowSeconds, windowSeconds.ToString());
        var cache = tester.GetService<AdminSettingsCache>();
        await cache.RefreshAllAdminSettings(conn);

        var client = tester.CreateHttpClient();
        return (tester, client);
    }

    private static async Task<HttpResponseMessage> SendRequest(HttpClient client, string url, string method)
    {
        return method == "POST"
            ? await client.PostAsync(url, new StringContent("[]", Encoding.UTF8, "application/json"))
            : await client.GetAsync(url);
    }
}
