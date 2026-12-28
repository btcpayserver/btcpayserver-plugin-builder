using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PluginBuilder.DataModels;
using PluginBuilder.HostedServices;
using PluginBuilder.Services;
using Xunit;
using Xunit.Abstractions;
using static Microsoft.Playwright.Assertions;

namespace PluginBuilder.Tests;

public class TurnstileVerifierTests
{
    [Theory]
    [InlineData(null, "secret")]
    [InlineData("site", null)]
    [InlineData(" ", "secret")]
    public async Task WithoutBothKeysItIsOffAndNeverCallsCloudflare(string? siteKey, string? secret)
    {
        var handler = new StubHandler(_ => Json("{\"success\":false}"));
        var verifier = Verifier(siteKey, secret, handler);

        Assert.False(verifier.Enabled);
        Assert.True(await verifier.VerifyAsync(null, null, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task APassingTokenIsVerifiedServerSideWithTheSecret()
    {
        var handler = new StubHandler(_ => Json("{\"success\":true,\"error-codes\":[]}"));
        var verifier = Verifier("site-key", "secret-key", handler);

        Assert.True(verifier.Enabled);
        Assert.Equal("site-key", verifier.SiteKey);
        Assert.True(await verifier.VerifyAsync("token-from-widget", "203.0.113.7", CancellationToken.None));

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri("https://challenges.cloudflare.com/turnstile/v0/siteverify"), request.RequestUri);
        Assert.Contains("secret=secret-key", body);
        Assert.Contains("response=token-from-widget", body);
        Assert.Contains("remoteip=203.0.113.7", body);
    }

    [Theory]
    [InlineData("{\"success\":false,\"error-codes\":[\"invalid-input-response\"]}")]
    [InlineData("{\"success\":\"true\"}")]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task AnythingButSuccessTrueIsARefusal(string reply)
    {
        var verifier = Verifier("site", "secret", new StubHandler(_ => Json(reply)));
        Assert.False(await verifier.VerifyAsync("token", null, CancellationToken.None));
    }

    [Fact]
    public async Task AnUnreachableOrFailingCloudflareIsARefusal()
    {
        Assert.False(await Verifier("site", "secret", new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)))
            .VerifyAsync("token", null, CancellationToken.None));
        Assert.False(await Verifier("site", "secret", new StubHandler(_ => throw new HttpRequestException("down")))
            .VerifyAsync("token", null, CancellationToken.None));
        // HttpClient reports its own timeout as a cancellation the caller did not ask for.
        Assert.False(await Verifier("site", "secret", new StubHandler(_ => throw new TaskCanceledException("timeout")))
            .VerifyAsync("token", null, CancellationToken.None));
    }

    [Fact]
    public async Task AMissingOrOversizedTokenIsRefusedWithoutARequest()
    {
        var handler = new StubHandler(_ => Json("{\"success\":true}"));
        var verifier = Verifier("site", "secret", handler);

        Assert.False(await verifier.VerifyAsync(null, null, CancellationToken.None));
        Assert.False(await verifier.VerifyAsync(" ", null, CancellationToken.None));
        Assert.False(await verifier.VerifyAsync(new string('a', 2049), null, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheCallersCancellationIsNotSwallowed()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var verifier = Verifier("site", "secret", new StubHandler(_ => throw new TaskCanceledException()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verifier.VerifyAsync("token", null, cts.Token));
    }

    private static TurnstileVerifier Verifier(string? siteKey, string? secret, StubHandler handler)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TURNSTILE_SITEKEY"] = siteKey,
            ["TURNSTILE_SECRET"] = secret
        }).Build();
        return new TurnstileVerifier(configuration, new StubFactory(handler), NullLogger<TurnstileVerifier>.Instance);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            cancellationToken.ThrowIfCancellationRequested();
            return respond(request);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(HttpClientNames.Turnstile, name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }
}

[Collection(nameof(NonParallelizableCollectionDefinition))]
public class TurnstileFormTests(ITestOutputHelper logs) : UnitTestBase(logs)
{
    private ServerTester CreateWithTurnstile(FakeVerifier fake)
    {
        var tester = Create("TurnstileOn");
        tester.ReuseDatabase = false;
        tester.ConfigureServices = services =>
        {
            WithoutBackgroundServices(services);
            services.Replace(ServiceDescriptor.Singleton<ITurnstileVerifier>(fake));
        };
        return tester;
    }

    [Fact]
    public async Task WhenOnRegistrationNeedsAPassingCheck()
    {
        var fake = new FakeVerifier();
        await using var tester = CreateWithTurnstile(fake);
        await tester.Start();
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        using var client = BrowserClient(tester);

        var page = await (await client.GetAsync("/register")).Content.ReadAsStringAsync();
        Assert.Contains("class=\"cf-turnstile\" data-sitekey=\"test-site-key\"", page);
        Assert.Contains("https://challenges.cloudflare.com/turnstile/v0/api.js", page);

        var refused = $"turnstile-refused-{Guid.NewGuid():N}@example.com";
        using (var response = await client.PostAsync("/register", Form(refused, AntiforgeryToken(page), null)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("Please complete the human check and try again.", await response.Content.ReadAsStringAsync());
        }
        Assert.False(await UserExists(conn, refused));

        var wrong = $"turnstile-wrong-{Guid.NewGuid():N}@example.com";
        using (var response = await client.PostAsync("/register", Form(wrong, AntiforgeryToken(page), "bad-token")))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(await UserExists(conn, wrong));

        var accepted = $"turnstile-passed-{Guid.NewGuid():N}@example.com";
        using (var response = await client.PostAsync("/register", Form(accepted, AntiforgeryToken(page), FakeVerifier.PassingToken)))
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(await UserExists(conn, accepted));
        Assert.Equal(new[] { null, "bad-token", FakeVerifier.PassingToken }, fake.Tokens);
    }

    [Fact]
    public async Task RejectedPasswordRecoveryIgnoresPostedFormSubmitted()
    {
        await using var tester = CreateWithTurnstile(new FakeVerifier());
        await tester.Start();
        using var client = BrowserClient(tester);
        var page = await client.GetStringAsync("/forgotpassword");

        using var response = await client.PostAsync("/forgotpassword", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = "recover@example.com",
            ["FormSubmitted"] = "true",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Please complete the human check and try again.", html);
        Assert.DoesNotContain("If an account exists for the email address you entered", html);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasswordRecoveryChecksTurnstileBeforeLookingUpTheAccount(bool registered)
    {
        var fake = new FakeVerifier();
        await using var tester = new PlaywrightTester(Log, CreateWithTurnstile(fake));
        var tokensAtLookup = new List<string?>();
        tester.Server.ConfigureServices += services => services.AddScoped<IUserStore<IdentityUser>>(provider =>
            new ObservedUserStore(provider.GetRequiredService<IdentityDbContext<IdentityUser>>(),
                () => tokensAtLookup.Add(fake.Tokens.LastOrDefault())));
        await tester.StartAsync();
        await tester.ConfigureMailpitSmtp();
        var email = $"recover-{Guid.NewGuid():N}@example.com";
        if (registered)
            await tester.CreateConfirmedUser(email);

        // Simulate the widget adding its hidden field and let the browser submit the form.
        var page = tester.Page!;
        await page.RouteAsync("https://challenges.cloudflare.com/turnstile/v0/api.js", route => route.FulfillAsync(new()
        {
            ContentType = "application/javascript",
            Body = """
                document.querySelector('.cf-turnstile').innerHTML = '<input type="hidden" name="cf-turnstile-response">';
                """
        }));
        await tester.GoToUrl("/forgotpassword");
        await page.FillAsync("#Email", email);
        var responseField = page.Locator(
            "form[action='/forgotpassword'] .cf-turnstile[data-sitekey='test-site-key'] input[name='cf-turnstile-response']");

        async Task Submit(string? token)
        {
            if (token is null)
                await responseField.EvaluateAsync("input => input.remove()");
            else
                await responseField.EvaluateAsync("(input, token) => input.value = token", token);
            await page.ClickAsync("#ResetPassword");
        }

        using var mailpit = tester.Server.GetMailPitClient();
        tokensAtLookup.Clear();
        foreach (var token in new[] { null, "bad-token" })
        {
            await Submit(token);
            await Expect(page.Locator(".validation-summary-errors")).ToContainTextAsync("Please complete the human check and try again.");
            Assert.Empty(tokensAtLookup);
            Assert.Empty((await mailpit.Search($"to:\"{email}\"")).Messages);
        }

        await Submit(FakeVerifier.PassingToken);
        await Expect(page.Locator("body")).ToContainTextAsync("If an account exists for the email address you entered");
        await Expect(page.Locator(".cf-turnstile")).ToHaveCountAsync(0);
        Assert.Equal(new[] { null, "bad-token", FakeVerifier.PassingToken }, fake.Tokens);
        Assert.Equal(FakeVerifier.PassingToken, Assert.Single(tokensAtLookup));
        var messages = (await mailpit.Search($"to:\"{email}\"")).Messages;
        if (registered)
            Assert.Equal("Reset your password on BTCPay Server Plugin Builder", Assert.Single(messages).Subject);
        else
            Assert.Empty(messages);
    }

    private sealed class ObservedUserStore(IdentityDbContext<IdentityUser> db, Action onLookup)
        : UserStore<IdentityUser, IdentityRole, IdentityDbContext<IdentityUser>>(db)
    {
        public override Task<IdentityUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default)
        {
            onLookup();
            return base.FindByEmailAsync(normalizedEmail, cancellationToken);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("test-site-key")]
    public async Task WhenOffRegistrationWorksAsBeforeAndNeitherFormShowsAWidget(string? siteKey)
    {
        await using var tester = Create("TurnstileOff");
        tester.ReuseDatabase = false;
        tester.ConfigureServices = WithoutBackgroundServices;
        tester.ConfigureApplication = app => app.Configuration["TURNSTILE_SITEKEY"] = siteKey;
        await tester.Start();
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        var verifier = tester.GetService<ITurnstileVerifier>();
        Assert.Equal(siteKey, verifier.SiteKey);
        Assert.False(verifier.Enabled);
        using var client = BrowserClient(tester);

        var page = await (await client.GetAsync("/register")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("cf-turnstile", page);
        Assert.DoesNotContain("challenges.cloudflare.com", page);
        var recovery = await client.GetStringAsync("/forgotpassword");
        Assert.DoesNotContain("cf-turnstile", recovery);
        Assert.DoesNotContain("challenges.cloudflare.com", recovery);

        var email = $"turnstile-off-{Guid.NewGuid():N}@example.com";
        using var response = await client.PostAsync("/register", Form(email, AntiforgeryToken(page), null));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(await UserExists(conn, email));
    }

    // These forms need only the database, not background services for storage or builds.
    private static void WithoutBackgroundServices(IServiceCollection services)
    {
        foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType != typeof(DatabaseStartupHostedService)).ToArray())
            services.Remove(service);
    }

    private sealed class FakeVerifier : ITurnstileVerifier
    {
        public const string PassingToken = "passing-token";
        public List<string?> Tokens { get; } = new();
        public bool Enabled => true;
        public string? SiteKey => "test-site-key";

        public Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken cancellationToken)
        {
            Tokens.Add(string.IsNullOrEmpty(token) ? null : token);
            return Task.FromResult(token == PassingToken);
        }
    }

    private static FormUrlEncodedContent Form(string email, string antiforgeryToken, string? turnstileToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = "123456",
            ["ConfirmPassword"] = "123456",
            ["__RequestVerificationToken"] = antiforgeryToken
        };
        if (turnstileToken is not null)
            fields["cf-turnstile-response"] = turnstileToken;
        return new FormUrlEncodedContent(fields);
    }

    private static Task<bool> UserExists(Npgsql.NpgsqlConnection conn, string email) =>
        conn.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM \"AspNetUsers\" WHERE \"Email\" = @email)", new { email });

    private static HttpClient BrowserClient(ServerTester tester) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri(tester.WebApp.Urls.First(), UriKind.Absolute)
        };

    private static string AntiforgeryToken(string html)
    {
        var input = Regex.Match(html, "<input\\b(?=[^>]*\\bname=\"__RequestVerificationToken\")[^>]*>", RegexOptions.IgnoreCase);
        Assert.True(input.Success, "HTML did not contain an antiforgery token input.");
        var value = Regex.Match(input.Value, "\\bvalue=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        Assert.True(value.Success, "Antiforgery token input did not contain a value.");
        return WebUtility.HtmlDecode(value.Groups[1].Value);
    }
}
