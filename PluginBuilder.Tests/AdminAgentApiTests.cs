using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using Newtonsoft.Json.Linq;
using Npgsql;
using PluginBuilder.Authentication;
using PluginBuilder.Configuration;
using PluginBuilder.Controllers.Logic;
using PluginBuilder.DataModels;
using PluginBuilder.HostedServices;
using PluginBuilder.Services;
using PluginBuilder.Util;
using PluginBuilder.Util.Extensions;
using PluginBuilder.ViewModels.Admin;
using Xunit;
using Xunit.Abstractions;

namespace PluginBuilder.Tests;

public class AdminAgentApiTests(ITestOutputHelper logs) : UnitTestBase(logs)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedReviewSurvivesCacheFailureAndStillAttemptsOwnerEmail(bool emailFails)
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        var connections = tester.GetService<DBConnectionFactory>();
        await using var conn = await connections.Open();
        var slug = new PluginSlug("review-cache-failure");
        await conn.NewPlugin(slug, admin.Id);
        var id = await conn.CreateListingRequest(slug, "Release", "Proof", "Reviews", null, admin.Id);
        var emails = new RecordingEmailService(emailFails);
        var service = new ListingReviewService(connections, emails, new FailingOutputCache(), NullLogger<ListingReviewService>.Instance);
        Assert.Equal(ListingReviewService.Outcome.Completed,
            await service.Review(id, admin.Id, true, "Approved", _ => "https://example.com/plugin"));
        Assert.Equal(1, emails.Attempts);
        Assert.Equal("approved", await conn.ExecuteScalarAsync<string>("SELECT status FROM plugin_listing_requests WHERE id = @id", new { id }));
        Assert.Equal("listed", await conn.ExecuteScalarAsync<string>("SELECT visibility::text FROM plugins WHERE slug = @slug", new { slug = slug.ToString() }));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_events WHERE type = 'listing.approved'"));
        Assert.Equal(ListingReviewService.Outcome.AlreadyProcessed,
            await service.Review(id, admin.Id, true, "Retry", _ => "https://example.com/plugin"));
        Assert.Equal(1, emails.Attempts);
    }

    private sealed class RecordingEmailService(bool fail) : EmailService(null!, null!, NullLogger<EmailService>.Instance)
    {
        public int Attempts { get; private set; }
        protected override Task<List<string>> DeliverEmail(IEnumerable<InternetAddress> toList, string subject, string messageText, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (fail) throw new OperationCanceledException("Simulated delivery timeout");
            return Task.FromResult(toList.Select(address => address.ToString()).ToList());
        }
    }

    private sealed class FailingOutputCache : IOutputCacheStore
    {
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => ValueTask.FromResult<byte[]?>(null);
        public ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken) => ValueTask.FromException(new InvalidOperationException("Simulated cache failure"));
    }

    [Fact]
    public async Task AuditsOnlyAuthenticatedRequestsIncludingAccessDenials()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var ordinary = await AddUser(users, "ordinary@example.com");
        var admin = await AddUser(users, "admin@example.com", true);
        using var client = tester.CreateHttpClient();
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await conn.ExecuteAsync("DELETE FROM admin_api_audit");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/me?secret=not-recorded")).StatusCode);
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit"));
        client.SetBasicAuth(admin.Email!, "wrong-password");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/me")).StatusCode);
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminTokenAuthenticationHandler.Prefix + new string('0', 64));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/me")).StatusCode);
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit"));
        client.SetBasicAuth(ordinary.Email!, "test-password:with-colons:123");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/me")).StatusCode);
        client.SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        var token = await IssueToken(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token["token"]!.Value<string>());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/me?secret=not-recorded")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/admin/access-tokens", new { name = "forbidden" })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-token-secret");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/me")).StatusCode);

        // The response body can arrive before the middleware completes its audit UPDATE.
        using var auditCompletionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                   "SELECT count(*) FROM admin_api_audit WHERE completed_at IS NOT NULL",
                   cancellationToken: auditCompletionTimeout.Token)) < 4)
            await Task.Delay(10, auditCompletionTimeout.Token);

        Assert.Equal(4, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit WHERE user_id IS NULL"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit WHERE user_id = @id AND status_code = 403", new { id = ordinary.Id }));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit WHERE user_id = @id AND token_id IS NULL AND status_code = 201", new { id = admin.Id }));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit WHERE token_id = @id AND status_code = 200 AND path = '/api/v1/admin/me'", new { id = token["id"]!.ToObject<Guid>() }));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit WHERE token_id = @id AND status_code = 401", new { id = token["id"]!.ToObject<Guid>() }));
    }

    [Fact]
    public async Task AdminRoutingFailuresDoNotAuthenticateOrCreateAuditRows()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        Assert.True((await users.SetLockoutEnabledAsync(admin, true)).Succeeded);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");

        using var authenticatedResponse = await client.PostAsync("/api/v1/admin/me", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, authenticatedResponse.StatusCode);
        client.SetBasicAuth(admin.Email!, "wrong-password");
        using var response = await client.PostAsync("/api/v1/admin/me", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/admin/route-that-does-not-exist")).StatusCode);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_api_audit"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT \"AccessFailedCount\" FROM \"AspNetUsers\" WHERE \"Id\" = @id", new { id = admin.Id }));
    }

    [Fact]
    public async Task StoppingRepeatedHostsClosesBothDatabasePools()
    {
        await using var observer = new NpgsqlConnection("Host=127.0.0.1;Port=61932;Username=postgres;Database=postgres;Pooling=false");
        await observer.OpenAsync();
        for (var i = 0; i < 3; i++)
        {
            await using var tester = await StartAdminServer();
            // Keep the database until after the assertion: dropping it terminates
            // sessions and would hide a pool that outlived its host.
            tester.ReuseDatabase = true;
            try
            {
                var database = tester.GetService<DBConnectionFactory>().ConnectionString.Database;
                await using (var connection = await tester.GetService<DBConnectionFactory>().Open())
                    await connection.ExecuteScalarAsync<int>("SELECT 1");
                await using (var connection = await tester.GetService<NpgsqlDataSource>().OpenConnectionAsync())
                    await connection.ExecuteScalarAsync<int>("SELECT 1");
                const string sessions = "SELECT count(*) FROM pg_stat_activity WHERE datname = @database";
                Assert.True(await observer.ExecuteScalarAsync<int>(sessions, new { database }) >= 2);
                await tester.DisposeAsync();
                // PostgreSQL may take a moment to process the closed sockets.
                var remaining = 0;
                for (var attempt = 0; attempt < 50; attempt++)
                {
                    remaining = await observer.ExecuteScalarAsync<int>(sessions, new { database });
                    if (remaining == 0) break;
                    await Task.Delay(100);
                }
                Assert.Equal(0, remaining);
            }
            finally
            {
                tester.ReuseDatabase = false;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TokenListMarksCredentialInvalidationAndKeepsFreshTokensUsable(bool enableTwoFactor)
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "status-admin@example.com", true);
        var other = await AddUser(users, "unaffected-admin@example.com", true);
        var tokens = scope.ServiceProvider.GetRequiredService<AdminAccessTokenService>();
        var old = (await tokens.Create(admin.Id, "Existing automation", 30, admin.SecurityStamp))!;
        var unaffected = (await tokens.Create(other.Id, "Other automation", 30, other.SecurityStamp))!;
        Assert.False(Assert.Single(await tokens.List(admin.Id)).Invalidated);
        using var agent = tester.CreateHttpClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", old.Token);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);

        Assert.True((enableTwoFactor
            ? await users.SetTwoFactorEnabledAsync(admin, true)
            : await users.UpdateSecurityStampAsync(admin)).Succeeded);
        var invalidated = Assert.Single(await tokens.List(admin.Id));
        Assert.True(invalidated.Invalidated);
        Assert.Null(invalidated.RevokedAt);
        Assert.True(invalidated.ExpiresAt > DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        Assert.False(Assert.Single(await tokens.List(other.Id)).Invalidated);
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", unaffected.Token);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);

        var fresh = (await tokens.Create(admin.Id, "Reconnected automation", 30, await users.GetSecurityStampAsync(admin)))!;
        Assert.False((await tokens.List(admin.Id)).Single(token => token.Id == fresh.Id).Invalidated);
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fresh.Token);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        if (!enableTwoFactor)
        {
            using var owner = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
            var json = await owner.GetStringAsync("/api/v1/admin/access-tokens");
            var listed = JArray.Parse(json);
            Assert.True(listed.Single(token => token["id"]!.ToObject<Guid>() == old.Id).Value<bool>("invalidated"));
            Assert.False(listed.Single(token => token["id"]!.ToObject<Guid>() == fresh.Id).Value<bool>("invalidated"));
            Assert.DoesNotContain("securityStamp", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("tokenHash", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(old.Token, json);
            Assert.DoesNotContain(fresh.Token, json);
        }
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(null, "CURRENT", true)]
    [InlineData("OLD", null, true)]
    public async Task TokenInvalidationMatchesNullableCredentialComparison(string? tokenStamp, string? accountStamp, bool invalidated)
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "legacy-status@example.com", true);
        var tokens = scope.ServiceProvider.GetRequiredService<AdminAccessTokenService>();
        var issued = (await tokens.Create(admin.Id, "Legacy automation", 30, admin.SecurityStamp))!;
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await conn.ExecuteAsync("""
            UPDATE admin_access_tokens SET security_stamp = @tokenStamp WHERE id = @id;
            UPDATE "AspNetUsers" SET "SecurityStamp" = @accountStamp WHERE "Id" = @userId
            """, new { tokenStamp, accountStamp, id = issued.Id, userId = admin.Id });
        Assert.Equal(invalidated, Assert.Single(await tokens.List(admin.Id)).Invalidated);
        using var client = tester.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        Assert.Equal(invalidated ? HttpStatusCode.Unauthorized : HttpStatusCode.OK,
            (await client.GetAsync("/api/v1/admin/me")).StatusCode);
    }

    private async Task<ServerTester> StartAdminServer(string? logFile = null)
    {
        var tester = Create();
        tester.ReuseDatabase = false;
        tester.ConfigureServices = services =>
        {
            foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType != typeof(DatabaseStartupHostedService)).ToArray())
                services.Remove(service);
            var options = (PluginBuilderOptions)services.Single(service => service.ServiceType == typeof(PluginBuilderOptions)).ImplementationInstance!;
            services.AddSingleton(new PluginBuilderOptions
            {
                DataDir = options.DataDir, BuildBrokerUrl = options.BuildBrokerUrl,
                BuildBrokerTokenFile = options.BuildBrokerTokenFile, DebugLogFile = logFile,
                DebugLogLevel = options.DebugLogLevel, LogRetainCount = options.LogRetainCount
            });
        };
        await tester.Start();
        return tester;
    }

    private static async Task<IdentityUser> AddUser(UserManager<IdentityUser> users, string email, bool admin = false, string password = "test-password:with-colons:123", bool emailConfirmed = true)
    {
        var user = new IdentityUser { UserName = email, Email = email, EmailConfirmed = emailConfirmed };
        Assert.True((await users.CreateAsync(user, password)).Succeeded);
        if (admin)
            Assert.True((await users.AddToRoleAsync(user, Roles.ServerAdmin)).Succeeded);
        return user;
    }

    private static async Task<JObject> IssueToken(HttpClient client, string name = "Codex local review")
    {
        var response = await client.PostAsJsonAsync("/api/v1/admin/access-tokens", new { name, expiresInDays = 30 });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }

    private sealed class ApplicationLogFixture : IDisposable
    {
        public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("pluginbuilder-application-logs-").FullName;
        public string ConfiguredFile => Path.Combine(DirectoryPath, "application.log");
        public string FilePath(string name) => Path.Combine(DirectoryPath, name);
        public void Dispose() => Directory.Delete(DirectoryPath, true);
    }

    private sealed class UnprivilegedUnixFactAttribute : FactAttribute
    {
        public UnprivilegedUnixFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Requires Unix directory permissions.";
            else if (Environment.UserName == "root")
                Skip = "Requires a user without root permission bypass.";
        }
    }

    [UnprivilegedUnixFact]
    [UnsupportedOSPlatform("windows")]
    public async Task ApplicationLogAccessFailureIsNotAnEmptySuccessfulListing()
    {
        using var files = new ApplicationLogFixture();
        var directory = Path.Combine(files.DirectoryPath, "logs");
        Directory.CreateDirectory(directory);
        var log = Path.Combine(directory, "application.log");
        const string content = "Fictional application error";
        await File.WriteAllTextAsync(log, content);
        await using var tester = await StartAdminServer(log);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        var token = await IssueToken(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value<string>("token"));
        const string listing = "/api/v1/admin/server/logs";
        Assert.Single(JObject.Parse(await client.GetStringAsync(listing))["items"]!);

        var permissions = File.GetUnixFileMode(files.DirectoryPath);
        try
        {
            File.SetUnixFileMode(files.DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.False(Directory.Exists(directory), "The fixture must deny traversal to the configured log directory.");
            foreach (var route in new[] { listing, listing + "/application.log" })
            {
                using var response = await client.GetAsync(route);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.DoesNotContain(files.DirectoryPath, await response.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            File.SetUnixFileMode(files.DirectoryPath, permissions);
        }

        Assert.Equal(content, JObject.Parse(await client.GetStringAsync(listing + "/application.log")).Value<string>("text"));
        File.Delete(log);
        foreach (var removeDirectory in new[] { false, true })
        {
            if (removeDirectory)
                Directory.Delete(directory);
            var empty = JObject.Parse(await client.GetStringAsync(listing));
            Assert.True(empty.Value<bool>("configured"));
            Assert.Empty(empty["items"]!);
            Assert.False(empty.Value<bool>("hasMore"));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(listing + "/application.log")).StatusCode);
    }

    [Fact]
    public async Task ApplicationLogsUseTheAdminBoundaryAndRevocableTokens()
    {
        using var files = new ApplicationLogFixture();
        await File.WriteAllTextAsync(files.FilePath("application-old.log"), "Earlier application error");
        await File.WriteAllTextAsync(files.FilePath("application-new.log"), "Application error: fictional failure\n   at Example.Run()");
        File.SetLastWriteTimeUtc(files.FilePath("application-old.log"), DateTime.UtcNow.AddDays(-1));
        await File.WriteAllTextAsync(files.FilePath("outside.log"), "This is not an application log");
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var ordinary = await AddUser(users, "ordinary@example.com");
        var admin = await AddUser(users, "admin@example.com", true);
        using var client = tester.CreateHttpClient();
        const string list = "/api/v1/admin/server/logs";
        const string read = list + "/application-new.log";
        foreach (var route in new[] { list, read })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);
        client.SetBasicAuth(ordinary.Email!, "test-password:with-colons:123");
        foreach (var route in new[] { list, read })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
        client.SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        var token = await IssueToken(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value<string>("token"));
        using var listed = await client.GetAsync(list + "?limit=1");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.True(listed.Headers.CacheControl!.NoStore);
        var rawList = await listed.Content.ReadAsStringAsync();
        Assert.DoesNotContain(files.DirectoryPath, rawList);
        var first = JObject.Parse(rawList);
        Assert.True(first.Value<bool>("configured"));
        Assert.True(first.Value<bool>("hasMore"));
        Assert.Equal("application-new.log", Assert.Single(first["items"]!).Value<string>("name"));
        var second = JObject.Parse(await client.GetStringAsync(list + "?limit=1&offset=" + first["nextOffset"]));
        Assert.Equal("application-old.log", Assert.Single(second["items"]!).Value<string>("name"));
        Assert.False(second.Value<bool>("hasMore"));
        Assert.Equal(JTokenType.Null, second["nextOffset"]!.Type);
        var content = JObject.Parse(await client.GetStringAsync(read));
        Assert.Equal(await File.ReadAllTextAsync(files.FilePath("application-new.log")), content.Value<string>("text"));
        foreach (var file in new[] { "outside.log", "..%5Coutside.log", "%2Fetc%2Fpasswd" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(list + "/" + file)).StatusCode);
        var audit = JObject.Parse(await client.GetStringAsync("/api/v1/admin/audit?tokenId=" + token["id"]));
        Assert.Contains(audit["items"]!, row => row.Value<string>("path") == read);
        Assert.True((await scope.ServiceProvider.GetRequiredService<AdminAccessTokenService>()
            .Revoke(admin.Id, token["id"]!.ToObject<Guid>(), admin.SecurityStamp)).GetValueOrDefault());
        foreach (var route in new[] { list, read })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);
    }

    [SymbolicLinkFact]
    public async Task ApplicationLogsExcludeSymbolicLinks()
    {
        using var files = new ApplicationLogFixture();
        await File.WriteAllTextAsync(files.FilePath("application-regular.log"), "Fictional application error");
        await File.WriteAllTextAsync(files.FilePath("outside.log"), "This is not an application log");
        File.CreateSymbolicLink(files.FilePath("application-linked.log"), files.FilePath("outside.log"));
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");

        const string list = "/api/v1/admin/server/logs";
        var filesListed = JObject.Parse(await client.GetStringAsync(list));
        Assert.Equal("application-regular.log", Assert.Single(filesListed["items"]!).Value<string>("name"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(list + "/application-linked.log")).StatusCode);
    }

    [Theory]
    [InlineData("é", 1)]
    [InlineData("€", 1)]
    [InlineData("€", 2)]
    [InlineData("🔧", 1)]
    [InlineData("🔧", 2)]
    [InlineData("🔧", 3)]
    public async Task ApplicationLogRetriesIncompleteUtf8TailsWithoutCorruptingPagination(string character, int writtenBytes)
    {
        using var files = new ApplicationLogFixture();
        var path = files.FilePath("application-partial.log");
        var prefix = new string('x', 17000);
        var characterBytes = Encoding.UTF8.GetBytes(character);
        await using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await writer.WriteAsync(Encoding.UTF8.GetBytes(prefix));
        await writer.WriteAsync(characterBytes.AsMemory(0, writtenBytes));
        await writer.FlushAsync();
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        const string route = "/api/v1/admin/server/logs/application-partial.log";

        using (var incomplete = await client.GetAsync(route))
        {
            Assert.Equal(HttpStatusCode.Conflict, incomplete.StatusCode);
            var error = JObject.Parse(await incomplete.Content.ReadAsStringAsync());
            Assert.Contains("UTF-8", error.Value<string>("message") ?? "");
            Assert.Null(error["text"]);
        }

        await writer.WriteAsync(characterBytes.AsMemory(writtenBytes));
        await writer.FlushAsync();
        var chunks = new List<string>();
        long? before = null;
        for (var pageNumber = 0; pageNumber < 4; pageNumber++)
        {
            var page = JObject.Parse(await client.GetStringAsync(route + (before is null ? "" : "?before=" + before)));
            var text = page.Value<string>("text")!;
            Assert.DoesNotContain('\uFFFD', text);
            Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, 16384);
            Assert.Equal(before ?? writer.Length, page.Value<long>("endOffset"));
            chunks.Insert(0, text);
            if (!page.Value<bool>("hasMore"))
            {
                Assert.Equal(0, page.Value<long>("startOffset"));
                Assert.Equal(JTokenType.Null, page["nextBefore"]!.Type);
                break;
            }
            var next = long.Parse(page.Value<string>("nextBefore")!);
            Assert.InRange(next, 1, (before ?? writer.Length) - 1);
            before = next;
        }
        Assert.Equal(prefix + character, string.Concat(chunks));
    }

    [Fact]
    public async Task ApplicationLogPreservesReplacementCharactersAndMalformedByteFallback()
    {
        using var files = new ApplicationLogFixture();
        var cases = new[]
        {
            (Name: "application-literal.log", Bytes: Encoding.UTF8.GetBytes("Fictional replacement: \uFFFD")),
            (Name: "application-malformed.log", Bytes: new byte[] { 0xff })
        };
        foreach (var item in cases)
            await File.WriteAllBytesAsync(files.FilePath(item.Name), item.Bytes);
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");

        foreach (var item in cases)
        {
            using var response = await client.GetAsync("/api/v1/admin/server/logs/" + item.Name);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = JObject.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(Encoding.UTF8.GetString(item.Bytes), page.Value<string>("text"));
        }
    }

    [Fact]
    public async Task ApplicationLogOlderPagesPreserveMalformedUtf8Fallback()
    {
        using var files = new ApplicationLogFixture();
        var prefix = new string('A', 100);
        var tail = new string('b', 16383);
        // The page boundary skips 0x82 and returns a cursor immediately after the malformed prefix.
        var bytes = Encoding.ASCII.GetBytes(prefix).Concat(new byte[] { 0xe2, 0x82 })
            .Concat(Encoding.ASCII.GetBytes(tail)).ToArray();
        await File.WriteAllBytesAsync(files.FilePath("application-malformed-pages.log"), bytes);
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        const string route = "/api/v1/admin/server/logs/application-malformed-pages.log";

        using var newestResponse = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, newestResponse.StatusCode);
        var newest = JObject.Parse(await newestResponse.Content.ReadAsStringAsync());
        Assert.Equal(tail, newest.Value<string>("text"));
        Assert.Equal(102, newest.Value<long>("startOffset"));
        Assert.True(newest.Value<bool>("hasMore"));
        Assert.Equal("102", newest.Value<string>("nextBefore"));

        using var olderResponse = await client.GetAsync(route + "?before=" + newest.Value<string>("nextBefore"));
        Assert.Equal(HttpStatusCode.OK, olderResponse.StatusCode);
        var older = JObject.Parse(await olderResponse.Content.ReadAsStringAsync());
        Assert.Equal(prefix + "\uFFFD", older.Value<string>("text"));
        Assert.Equal(102, older.Value<long>("endOffset"));
        Assert.True(older.Value<long>("endOffset") < older.Value<long>("sizeBytes"));
        Assert.False(older.Value<bool>("hasMore"));
        Assert.Equal(Encoding.UTF8.GetString(bytes), older.Value<string>("text") + newest.Value<string>("text"));
        foreach (var page in new[] { newest, older })
            Assert.InRange(page.Value<long>("endOffset") - page.Value<long>("startOffset"), 1, 16384);
    }

    [Fact]
    public async Task ApplicationLogPagesAdvanceThroughMalformedUtf8ContinuationBytes()
    {
        using var files = new ApplicationLogFixture();
        var bytes = new byte[] { (byte)'A' }.Concat(Enumerable.Repeat((byte)0x80, 32768))
            .Append((byte)'\n').ToArray();
        await File.WriteAllBytesAsync(files.FilePath("application-continuations.log"), bytes);
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        const string route = "/api/v1/admin/server/logs/application-continuations.log";
        var chunks = new List<string>();
        long? before = null;
        for (var pageNumber = 0; pageNumber < 4; pageNumber++)
        {
            var page = JObject.Parse(await client.GetStringAsync(route + (before is null ? "" : "?before=" + before)));
            var end = before ?? bytes.LongLength;
            Assert.Equal(end, page.Value<long>("endOffset"));
            chunks.Insert(0, page.Value<string>("text")!);
            if (!page.Value<bool>("hasMore"))
            {
                Assert.Equal(0, page.Value<long>("startOffset"));
                Assert.Equal(JTokenType.Null, page["nextBefore"]!.Type);
                break;
            }
            var next = long.Parse(page.Value<string>("nextBefore")!);
            Assert.InRange(next, 1, end - 1);
            Assert.Equal(page.Value<long>("startOffset"), next);
            Assert.InRange(end - next, 1, 16384);
            before = next;
        }
        Assert.Equal(Encoding.UTF8.GetString(bytes), string.Concat(chunks));
    }

    [Fact]
    public async Task ApplicationLogTailPagesPreserveUtf8AndRemainBoundedWhileTheFileGrows()
    {
        using var files = new ApplicationLogFixture();
        var path = files.FilePath("application-unicode.log");
        // Shift a page boundary into a multibyte character instead of ASCII.
        var expected = string.Concat(Enumerable.Repeat("Erro fictício: ação 🔧\n   at Example.Run()\n", 2000)) + "\n\n";
        await File.WriteAllTextAsync(path, expected, new UTF8Encoding(false));
        await using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        const string route = "/api/v1/admin/server/logs/application-unicode.log";
        var chunks = new List<string>();
        var exercisedCharacterBoundary = false;
        long? before = null;
        do
        {
            var page = JObject.Parse(await client.GetStringAsync(route + (before is null ? "" : "?before=" + before)));
            var text = page.Value<string>("text")!;
            Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, 16384);
            Assert.DoesNotContain('\uFFFD', text);
            Assert.Equal(before ?? writer.Length, page.Value<long>("endOffset"));
            exercisedCharacterBoundary |= page.Value<long>("startOffset") >
                Math.Max(0, page.Value<long>("endOffset") - 16384);
            chunks.Insert(0, text);
            if (!page.Value<bool>("hasMore"))
            {
                Assert.Equal(0, page.Value<long>("startOffset"));
                break;
            }
            var next = long.Parse(page.Value<string>("nextBefore")!);
            Assert.InRange(next, 1, (before ?? writer.Length) - 1);
            before = next;
            if (chunks.Count == 1)
            {
                writer.Seek(0, SeekOrigin.End);
                await writer.WriteAsync(Encoding.UTF8.GetBytes("New output\n"));
                await writer.FlushAsync();
            }
        } while (chunks.Count < 20);
        Assert.True(exercisedCharacterBoundary, "The fixture must exercise a UTF-8 character boundary adjustment.");
        Assert.Equal(expected, string.Concat(chunks));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(route + "?before=" + (writer.Length + 1))).StatusCode);
        var latest = JObject.Parse(await client.GetStringAsync(route));
        Assert.EndsWith("New output\n", latest.Value<string>("text"));
        writer.SetLength(0);
        var empty = JObject.Parse(await client.GetStringAsync(route));
        Assert.Equal("", empty.Value<string>("text"));
        Assert.False(empty.Value<bool>("hasMore"));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(route + "?before=" + before)).StatusCode);
    }

    [Fact]
    public async Task ApplicationLogsValidateBoundsAndDistinguishMissingConfigurationAndFiles()
    {
        using var files = new ApplicationLogFixture();
        await File.WriteAllTextAsync(files.FilePath("application-empty.log"), "");
        await using var tester = await StartAdminServer(files.ConfiguredFile);
        using var scope = tester.WebApp.Services.CreateScope();
        var admin = await AddUser(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "admin@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        const string list = "/api/v1/admin/server/logs";
        foreach (var suffix in new[] { "?offset=-1", "?limit=0", "?limit=101", "/application-empty.log?before=-1", "/application-empty.log?before=invalid" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(list + suffix)).StatusCode);
        File.Delete(files.FilePath("application-empty.log"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(list + "/application-empty.log")).StatusCode);

        await using var unconfigured = await StartAdminServer();
        using var otherScope = unconfigured.WebApp.Services.CreateScope();
        var otherAdmin = await AddUser(otherScope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), "other@example.com", true);
        using var other = unconfigured.CreateHttpClient().SetBasicAuth(otherAdmin.Email!, "test-password:with-colons:123");
        var unavailable = JObject.Parse(await other.GetStringAsync(list));
        Assert.False(unavailable.Value<bool>("configured"));
        Assert.Empty(unavailable["items"]!);
        Assert.False(unavailable.Value<bool>("hasMore"));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(list + "/application.log")).StatusCode);
    }

    [Fact]
    public async Task AgentCanInspectUsersBuildsAndReviewListingsWithAuditedRevocableToken()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        var owner = await AddUser(users, "owner@example.com");
        using var ordinary = tester.CreateHttpClient().SetBasicAuth(owner.UserName!, "test-password:with-colons:123");
        foreach (var resource in new[] { "me", "status", "users", "plugins", "listing-requests", "audit", "access-tokens" })
            Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync("/api/v1/admin/" + resource)).StatusCode);
        using var issuer = tester.CreateHttpClient().SetBasicAuth(admin.UserName!, "test-password:with-colons:123");
        var issued = await IssueToken(issuer);
        var tokenId = issued["id"]!.ToObject<Guid>();
        var token = issued["token"]!.Value<string>()!;
        Assert.DoesNotContain(token, await issuer.GetStringAsync("/api/v1/admin/access-tokens"));
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        Assert.Equal(AdminTokenAuthenticationHandler.Hash(token), await conn.ExecuteScalarAsync<string>("SELECT token_hash FROM admin_access_tokens WHERE id = @tokenId", new { tokenId }));
        var slug = new PluginSlug("agent-review");
        Assert.True(await conn.NewPlugin(slug, owner.Id));
        var buildId = await conn.NewBuild(slug, new PluginBuildParameters("https://github.com/example/plugin"), triggeredBy: owner.Id);
        await conn.ExecuteAsync("INSERT INTO builds_logs(plugin_slug, build_id, logs) VALUES (@slug, @buildId, 'first line'), (@slug, @buildId, 'last line')", new { slug = slug.ToString(), buildId });
        var requestId = await conn.CreateListingRequest(slug, "Release", "Telegram proof", "User reviews", null, owner.Id);
        using var agent = tester.CreateHttpClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var meResponse = await agent.GetAsync("/api/v1/admin/me");
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        Assert.False(meResponse.Headers.Contains("Set-Cookie"));
        var userJson = await agent.GetStringAsync($"/api/v1/admin/users/{owner.Id}");
        Assert.Contains(owner.Email!, userJson);
        Assert.DoesNotContain("passwordHash", userJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("securityStamp", userJson, StringComparison.OrdinalIgnoreCase);
        var userList = JObject.Parse(await agent.GetStringAsync("/api/v1/admin/users?email=owner%40example.com"));
        Assert.Single((JArray)userList["items"]!);
        var projects = JObject.Parse(await agent.GetStringAsync($"/api/v1/admin/plugins?userId={owner.Id}"));
        Assert.Single((JArray)projects["items"]!);
        Assert.Equal("unlisted", JObject.Parse(await agent.GetStringAsync($"/api/v1/admin/plugins/{slug}"))["visibility"]!.Value<string>());
        var build = JObject.Parse(await agent.GetStringAsync($"/api/v1/admin/plugins/{slug}/builds/{buildId}"));
        Assert.Equal(owner.Id, build["triggeredBy"]!.Value<string>());
        var logPage = JObject.Parse(await agent.GetStringAsync($"/api/v1/admin/plugins/{slug}/builds/{buildId}/logs?limit=1"));
        Assert.True(logPage["hasMore"]!.Value<bool>());
        Assert.Equal("last line", logPage["items"]![0]!["text"]!.Value<string>());
        var olderLogs = JObject.Parse(await agent.GetStringAsync($"/api/v1/admin/plugins/{slug}/builds/{buildId}/logs?before={logPage["nextCursor"]}"));
        Assert.Equal("first line", olderLogs["items"]![0]!["text"]!.Value<string>());
        var listings = JObject.Parse(await agent.GetStringAsync("/api/v1/admin/listing-requests"));
        Assert.Single((JArray)listings["items"]!);
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.GetAsync("/api/v1/admin/listing-requests?status=invalid")).StatusCode);
        var reviewPath = $"/api/v1/admin/listing-requests/{requestId}/review";
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync(reviewPath, new { decision = "reject", note = " " })).StatusCode);
        var approved = await agent.PostAsJsonAsync(reviewPath, new { decision = "approve", note = "Reviewed metadata and source.", reviewedBy = owner.Id });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var decision = JObject.Parse(await approved.Content.ReadAsStringAsync());
        Assert.Equal(admin.Id, decision["reviewedBy"]!.Value<string>());
        Assert.Equal(tokenId, decision["reviewedByToken"]!.ToObject<Guid>());
        Assert.Equal("listed", await conn.ExecuteScalarAsync<string>("SELECT visibility::text FROM plugins WHERE slug = @slug", new { slug = slug.ToString() }));
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync(reviewPath, new { decision = "reject", note = "Late conflicting review" })).StatusCode);
        var events = JObject.Parse(await agent.GetStringAsync("/api/v1/admin/events?type=listing.approved"));
        Assert.Equal(tokenId, events["events"]![0]!["data"]!["tokenId"]!.ToObject<Guid>());
        var audit = JObject.Parse(await agent.GetStringAsync($"/api/v1/admin/audit?tokenId={tokenId}"));
        Assert.Contains((JArray)audit["items"]!, row => row["path"]!.Value<string>() == reviewPath && row["statusCode"]!.Value<int?>() == 200);
        Assert.Contains((JArray)audit["items"]!, row => row["path"]!.Value<string>() == reviewPath && row["statusCode"]!.Value<int?>() == 409);
        Assert.DoesNotContain(token, audit.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsJsonAsync("/api/v1/admin/access-tokens", new { name = "Unauthorized replacement" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await issuer.DeleteAsync($"/api/v1/admin/access-tokens/{tokenId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/admin/events")).StatusCode);
        Assert.True(await conn.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM admin_api_audit WHERE token_id = @tokenId)", new { tokenId }));
    }

    [Fact]
    public async Task TokensRespectExpiryRoleRemovalPasswordChangeAndOwnership()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        var other = await AddUser(users, "other@example.com", true);
        using var issuer = tester.CreateHttpClient().SetBasicAuth(admin.UserName!, "test-password:with-colons:123");
        using var otherIssuer = tester.CreateHttpClient().SetBasicAuth(other.UserName!, "test-password:with-colons:123");
        var issued = await IssueToken(issuer);
        var tokenId = issued["id"]!.ToObject<Guid>();
        using var agent = tester.CreateHttpClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued["token"]!.Value<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await otherIssuer.DeleteAsync($"/api/v1/admin/access-tokens/{tokenId}")).StatusCode);
        Assert.Empty(JArray.Parse(await otherIssuer.GetStringAsync("/api/v1/admin/access-tokens")));
        await users.RemoveFromRoleAsync(admin, Roles.ServerAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        await users.AddToRoleAsync(admin, Roles.ServerAdmin);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await conn.ExecuteAsync("UPDATE admin_access_tokens SET expires_at = CURRENT_TIMESTAMP - INTERVAL '1 second' WHERE id = @tokenId", new { tokenId });
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        var second = await IssueToken(issuer, "Second token");
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second["token"]!.Value<string>());
        await users.UpdateSecurityStampAsync(admin);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPasswordLockoutsDoNotInterruptAdminTokens(bool browserLogin)
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        using var issuer = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        var issued = await IssueToken(issuer);
        using var agent = tester.CreateHttpClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued["token"]!.Value<string>());
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);

        using var browser = HttpTestHelpers.CreateBrowser(tester);
        using var attacker = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "wrong-password");
        for (var i = 0; i < 5; i++)
        {
            if (browserLogin)
            {
                var page = await browser.GetStringAsync("/login");
                using var response = await browser.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["Email"] = admin.Email!, ["Password"] = "wrong-password",
                    ["__RequestVerificationToken"] = HttpTestHelpers.AntiforgeryToken(page)
                }));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            else
                Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.GetAsync("/api/v1/admin/me")).StatusCode);
        }

        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        Assert.True(await conn.ExecuteScalarAsync<bool>(
            "SELECT \"LockoutEnabled\" AND \"LockoutEnd\" > CURRENT_TIMESTAMP FROM \"AspNetUsers\" WHERE \"Id\" = @id", new { id = admin.Id }));
        Assert.Equal(admin.SecurityStamp, await conn.ExecuteScalarAsync<string>(
            "SELECT \"SecurityStamp\" FROM \"AspNetUsers\" WHERE \"Id\" = @id", new { id = admin.Id }));
        Assert.False(await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS(SELECT 1 FROM admin_account_locks WHERE user_id = @id)", new { id = admin.Id }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await issuer.GetAsync("/api/v1/admin/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await issuer.GetAsync("/api/v1/admin/access-tokens")).StatusCode);
        // Use a fresh IP so this checks the account lockout even after exhausting the login rate limit.
        browser.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.10");
        var login = await browser.GetStringAsync("/login");
        using var deniedLogin = await browser.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = admin.Email!, ["Password"] = "test-password:with-colons:123",
            ["__RequestVerificationToken"] = HttpTestHelpers.AntiforgeryToken(login)
        }));
        Assert.Equal(HttpStatusCode.OK, deniedLogin.StatusCode);
        using var account = await browser.GetAsync("/account/details");
        Assert.Equal(HttpStatusCode.Redirect, account.StatusCode);
        Assert.Contains("/login", account.Headers.Location!.OriginalString);
        using var meResponse = await agent.GetAsync("/api/v1/admin/me");
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        var me = JObject.Parse(await meResponse.Content.ReadAsStringAsync());
        Assert.Equal(admin.Id, me.Value<string>("id"));
    }

    [Fact]
    public async Task ActiveAdministrativeSuspensionBlocksOnlyThatAccountsAdminTokens()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        var other = await AddUser(users, "other-admin@example.com", true);
        var tokens = tester.GetService<AdminAccessTokenService>();
        var issued = (await tokens.Create(admin.Id, "Suspended account", 30, admin.SecurityStamp))!;
        var otherIssued = (await tokens.Create(other.Id, "Unaffected account", 30, other.SecurityStamp))!;
        using var agent = tester.CreateHttpClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        using var otherAgent = tester.CreateHttpClient();
        otherAgent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherIssued.Token);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        // Admins cannot be locked through the API, but an already suspended account may later be given the role.
        // Keep the stamp unchanged to verify suspension independently of credential invalidation.
        await conn.ExecuteAsync("""
            INSERT INTO admin_account_locks(user_id, locked_until, reason, locked_by)
            VALUES (@id, CURRENT_TIMESTAMP + INTERVAL '5 minutes', 'Suspension fixture', @by)
            """, new { id = admin.Id, by = other.Id });
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await otherAgent.GetAsync("/api/v1/admin/me")).StatusCode);
        await conn.ExecuteAsync("""
            UPDATE admin_account_locks SET locked_until = CURRENT_TIMESTAMP - INTERVAL '1 second' WHERE user_id = @id
            """, new { id = admin.Id });
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
    }

    [Fact]
    public async Task BasicAuthRejectsMalformedHeadersAndDoesNotCreateBrowserSessions()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        using var client = tester.CreateHttpClient();
        foreach (var value in new[] { "!invalid!", Convert.ToBase64String(Encoding.UTF8.GetBytes("no-colon")), "Og==", "/w==" })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", value);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/me")).StatusCode);
        }
        client.SetBasicAuth(admin.UserName!, "test-password:with-colons:123");
        var response = await client.GetAsync("/api/v1/admin/me");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        await users.SetLockoutEndDateAsync(admin, DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/me")).StatusCode);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(null, 1)]
    [InlineData("", 0)]
    [InlineData("", 1)]
    public async Task BasicAuthRefusesMissingSecurityStampsWithoutChangingTokens(string? securityStamp, int failedAttempts)
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "missing-stamp@example.com", true);
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.UserName!, "test-password:with-colons:123");
        var issued = await IssueToken(client);
        var tokenId = issued["id"]!.ToObject<Guid>();
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        var slug = new PluginSlug("missing-stamp");
        Assert.True(await conn.NewPlugin(slug, admin.Id));
        using (var current = await client.GetAsync($"/api/v1/plugins/{slug}/builds"))
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);

        // Identity normally supplies a stamp; exercise inconsistent stored data without fixing it on sign-in.
        await conn.ExecuteAsync("""
            UPDATE "AspNetUsers" SET "SecurityStamp" = @securityStamp, "AccessFailedCount" = @failedAttempts WHERE "Id" = @id
            """, new { securityStamp, failedAttempts, id = admin.Id });

        using var adminRead = await client.GetAsync("/api/v1/admin/me");
        using var publisherRead = await client.GetAsync($"/api/v1/plugins/{slug}/builds");
        using var create = await client.PostAsJsonAsync("/api/v1/admin/access-tokens", new { name = "Missing stamp" });
        using var revoke = await client.DeleteAsync($"/api/v1/admin/access-tokens/{tokenId}");
        foreach (var response in new[] { adminRead, publisherRead, create, revoke })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(securityStamp, await conn.ExecuteScalarAsync<string?>(
            """SELECT "SecurityStamp" FROM "AspNetUsers" WHERE "Id" = @id""", new { id = admin.Id }));
        Assert.Equal(failedAttempts, await conn.ExecuteScalarAsync<int>(
            """SELECT "AccessFailedCount" FROM "AspNetUsers" WHERE "Id" = @id""", new { id = admin.Id }));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_access_tokens"));
        Assert.False(await conn.ExecuteScalarAsync<bool>("SELECT revoked_at IS NOT NULL FROM admin_access_tokens WHERE id = @tokenId", new { tokenId }));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_events WHERE type = 'admin.token_revoked'"));
    }

    [Theory]
    [InlineData(true, true, false, HttpStatusCode.Unauthorized)]
    [InlineData(true, true, true, HttpStatusCode.OK)]
    [InlineData(false, true, false, HttpStatusCode.OK)]
    [InlineData(true, false, false, HttpStatusCode.OK)]
    public async Task BasicAuthAppliesBrowserEmailVerificationPolicy(
        bool verificationRequired, bool smtpConfigured, bool emailConfirmed, HttpStatusCode expectedStatus)
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "email-policy@example.com", admin: true, emailConfirmed: emailConfirmed);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await conn.SettingsSetAsync(SettingsKeys.VerifiedEmailForLogin, verificationRequired ? "true" : "false");
        await tester.GetService<AdminSettingsCache>().RefreshIsVerifiedEmailRequiredForLogin(conn);
        if (smtpConfigured)
        {
            await tester.GetService<EmailService>().SaveEmailSettingsToDatabase(new EmailSettingsViewModel
            {
                Server = "smtp.example.com", Port = 587, Username = "plugin-builder@example.com",
                Password = "smtp-password", From = "plugin-builder@example.com"
            });
        }
        var slug = new PluginSlug("email-policy");
        Assert.True(await conn.NewPlugin(slug, admin.Id));
        using var client = tester.CreateHttpClient().SetBasicAuth(admin.UserName!, "test-password:with-colons:123");
        var paths = new[] { "/api/v1/admin/me", $"/api/v1/plugins/{slug}/builds" };
        foreach (var path in paths)
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        if (expectedStatus == HttpStatusCode.Unauthorized)
        {
            var token = await users.GenerateEmailConfirmationTokenAsync(admin);
            Assert.True((await users.ConfirmEmailAsync(admin, token)).Succeeded);
            foreach (var path in paths)
            {
                using var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.False(response.Headers.Contains("Set-Cookie"));
            }
        }
    }

    [Fact]
    public async Task BrowserCanCreateAndRevokeTokensWithAntiforgeryProtection()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri(tester.WebApp.Urls.First())
        };
        static string Csrf(string html) => WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        var loginHtml = await browser.GetStringAsync("/login");
        var login = await browser.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = admin.Email!, ["Password"] = "test-password:with-colons:123", ["__RequestVerificationToken"] = Csrf(loginHtml)
        }));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        const string path = "/account/admin-access-tokens";
        var page = await browser.GetStringAsync(path);
        var form = new Dictionary<string, string> { ["Creation.Name"] = "Browser agent", ["Creation.ExpiresInDays"] = "7" };
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync(path, new FormUrlEncodedContent(form))).StatusCode);
        form["__RequestVerificationToken"] = Csrf(page);
        var create = await browser.PostAsync(path, new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var html = await create.Content.ReadAsStringAsync();
        // Assert on booleans so failure messages never include the token or response body.
        var createdShowsToken = Regex.IsMatch(html, "pb_admin_[a-f0-9]{64}");
        Assert.True(createdShowsToken, "The creation response must display the token.");
        var getShowsToken = Regex.IsMatch(await browser.GetStringAsync(path), "pb_admin_[a-f0-9]{64}");
        Assert.False(getShowsToken, "The settings page must not display an existing token.");
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        var id = await conn.ExecuteScalarAsync<Guid>("SELECT id FROM admin_access_tokens WHERE name = 'Browser agent'");
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_access_tokens"));
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync($"{path}/{id}/revoke", new FormUrlEncodedContent(new Dictionary<string, string>()))).StatusCode);
        var revoke = await browser.PostAsync($"{path}/{id}/revoke", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = Csrf(html) }));
        Assert.Equal(HttpStatusCode.Redirect, revoke.StatusCode);
        Assert.True(await conn.ExecuteScalarAsync<bool>("SELECT revoked_at IS NOT NULL FROM admin_access_tokens WHERE id = @id", new { id }));
    }

    [Fact]
    public async Task StaleBrowserSessionsCannotCreateOrRevokeTokensAfterACredentialChange()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        const string path = "/account/admin-access-tokens";
        using var creator = HttpTestHelpers.CreateBrowser(tester);
        using var revoker = HttpTestHelpers.CreateBrowser(tester);
        await HttpTestHelpers.LogIn(creator, admin.Email!, "test-password:with-colons:123");
        await HttpTestHelpers.LogIn(revoker, admin.Email!, "test-password:with-colons:123");
        var creatorPage = await creator.GetStringAsync(path);

        var reset = await users.GeneratePasswordResetTokenAsync(admin);
        Assert.True((await users.ResetPasswordAsync(admin, reset, "new-password:123")).Succeeded);
        // Issue with the current stamp: this token is still usable after the credential change.
        var issued = (await tester.GetService<AdminAccessTokenService>().Create(admin.Id, "Current credentials", 30, admin.SecurityStamp))!;
        using var agent = tester.CreateHttpClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        // The old cookie can still read the list during periodic validation and learn the new token ID.
        var revokerPage = await revoker.GetStringAsync(path);
        Assert.Contains(issued.Id.ToString(), revokerPage);

        using var create = await creator.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Creation.Name"] = "Stale session", ["Creation.ExpiresInDays"] = "7",
            ["__RequestVerificationToken"] = HttpTestHelpers.AntiforgeryToken(creatorPage)
        }));
        using var revoke = await revoker.PostAsync($"{path}/{issued.Id}/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = HttpTestHelpers.AntiforgeryToken(revokerPage)
        }));

        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_access_tokens"));
        Assert.False(await conn.ExecuteScalarAsync<bool>("SELECT revoked_at IS NOT NULL FROM admin_access_tokens WHERE id = @id", new { id = issued.Id }));
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
        foreach (var (browser, response) in new[] { (creator, create), (revoker, revoke) })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/login", new Uri(browser.BaseAddress!, response.Headers.Location!).AbsolutePath);
            using var signedOut = await browser.GetAsync("/account/details");
            Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);
            Assert.Equal("/login", new Uri(browser.BaseAddress!, signedOut.Headers.Location!).AbsolutePath);
        }
    }

    [Fact]
    public async Task BasicTokenChangesWaitForAConcurrentCredentialChangeAndThenRefuse()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        using var issuer = tester.CreateHttpClient().SetBasicAuth(admin.Email!, "test-password:with-colons:123");
        var existing = await IssueToken(issuer);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await using var observer = await tester.GetService<DBConnectionFactory>().Open();
        // Hold a stamp change uncommitted, as Identity's update is while a password reset commits.
        await using var change = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("""UPDATE "AspNetUsers" SET "SecurityStamp" = 'ROTATED' WHERE "Id" = @id""", new { id = admin.Id }, change);
        var pending = new[]
        {
            issuer.PostAsJsonAsync("/api/v1/admin/access-tokens", new { name = "During the change", expiresInDays = 30 }),
            issuer.DeleteAsync($"/api/v1/admin/access-tokens/{existing["id"]}")
        };
        try
        {
            using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Both requests authenticated with the old stamp. A second waiter can block behind the first,
            // rather than directly behind our transaction.
            while (await observer.ExecuteScalarAsync<int>(new CommandDefinition("""
                       WITH RECURSIVE blocked(pid) AS (
                           SELECT @blockingPid
                           UNION
                           SELECT a.pid FROM pg_stat_activity a JOIN blocked b ON b.pid = ANY(pg_blocking_pids(a.pid))
                           WHERE a.datname = current_database()
                       )
                       SELECT count(*) FROM blocked WHERE pid <> @blockingPid
                       """, new { blockingPid = conn.ProcessID }, cancellationToken: waitTimeout.Token)) < 2)
            {
                Assert.All(pending, request => Assert.False(request.IsCompleted,
                    "Token creation and revocation must wait for the credential change."));
                await Task.Delay(10, waitTimeout.Token);
            }
            await change.CommitAsync(waitTimeout.Token);

            var responses = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
        }
        finally
        {
            await change.DisposeAsync();
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // Preserve the original failure while releasing both blocked requests.
            }
        }

        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_access_tokens"));
        Assert.False(await conn.ExecuteScalarAsync<bool>("SELECT revoked_at IS NOT NULL FROM admin_access_tokens"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_events WHERE type = 'admin.token_revoked'"));
        // The password did not change, so a new request authenticates with the new stamp.
        var retried = await IssueToken(issuer, "After the change");
        using var agent = tester.CreateHttpClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", retried["token"]!.Value<string>());
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/admin/me")).StatusCode);
    }

    [Fact]
    public async Task CompetingReviewersCannotOverwriteEachOther()
    {
        await using var tester = await StartAdminServer();
        using var scope = tester.WebApp.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var admin = await AddUser(users, "admin@example.com", true);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        var slug = new PluginSlug("review-race");
        await conn.NewPlugin(slug, admin.Id);
        var id = await conn.CreateListingRequest(slug, "Release", "Proof", "Reviews", null, admin.Id);
        var service = scope.ServiceProvider.GetRequiredService<ListingReviewService>();
        await using var observer = await tester.GetService<DBConnectionFactory>().Open();
        await using var blocker = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("SELECT id FROM plugin_listing_requests WHERE id = @id FOR UPDATE", new { id }, blocker);
        using var reviewsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = new[]
        {
            service.Review(id, admin.Id, true, "Approved", _ => null, reviewsTimeout.Token),
            service.Review(id, admin.Id, false, "Rejected", _ => null, reviewsTimeout.Token)
        };
        try
        {
            using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Both reviews must reach the pending row before either can finish.
            // A second waiter can block behind the first, rather than directly behind our transaction.
            while (await observer.ExecuteScalarAsync<int>(new CommandDefinition("""
                       WITH RECURSIVE blocked(pid) AS (
                           SELECT @blockingPid
                           UNION
                           SELECT a.pid FROM pg_stat_activity a JOIN blocked b ON b.pid = ANY(pg_blocking_pids(a.pid))
                           WHERE a.datname = current_database()
                       )
                       SELECT count(*) FROM blocked WHERE pid <> @blockingPid
                       """, new { blockingPid = conn.ProcessID }, cancellationToken: waitTimeout.Token)) < 2)
            {
                Assert.All(pending, review => Assert.False(review.IsCompleted,
                    "Both reviews must wait for the transaction holding the listing request."));
                await Task.Delay(10, waitTimeout.Token);
            }
            await blocker.CommitAsync(waitTimeout.Token);

            var outcomes = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(outcomes, o => o == ListingReviewService.Outcome.Completed);
            Assert.Single(outcomes, o => o == ListingReviewService.Outcome.AlreadyProcessed);
            var approved = await conn.ExecuteScalarAsync<bool>("SELECT status = 'approved' FROM plugin_listing_requests WHERE id = @id", new { id });
            Assert.Equal(approved, await conn.ExecuteScalarAsync<bool>("SELECT visibility = 'listed' FROM plugins WHERE slug = @slug", new { slug = slug.ToString() }));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM admin_events WHERE type IN ('listing.approved', 'listing.rejected')"));
        }
        finally
        {
            reviewsTimeout.Cancel();
            await blocker.DisposeAsync();
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // Preserve the original failure while releasing both blocked reviews.
            }
        }
    }
}
