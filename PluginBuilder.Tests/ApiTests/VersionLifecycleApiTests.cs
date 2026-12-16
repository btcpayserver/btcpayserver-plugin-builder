using System.Net;
using System.Text;
using Dapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using PluginBuilder.APIModels;
using PluginBuilder.DataModels;
using PluginBuilder.Events;
using PluginBuilder.Services;
using PluginBuilder.Tests.TestData;
using PluginBuilder.Util;
using PluginBuilder.Util.Extensions;
using PluginBuilder.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace PluginBuilder.Tests.ApiTests;

[Collection(nameof(NonParallelizableCollectionDefinition))]
public class VersionLifecycleApiTests(ITestOutputHelper logs) : UnitTestBase(logs)
{
    private static readonly JsonSerializerSettings SerializerSettings = new() { ContractResolver = new CamelCasePropertyNamesContractResolver() };

    [Fact]
    public async Task CanListReleaseUnreleaseSignAndRemoveVersion()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();

        var scenario = await CreatePublishedPluginScenarioAsync(tester);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();

        var queuedBuildId = await conn.NewBuild(new PluginSlug(scenario.PluginSlug), new PluginBuildParameters(ServerTester.RepoUrl)
        {
            GitRef = ServerTester.GitRef,
            PluginDirectory = ServerTester.PluginDir
        });

        var listResponse = await scenario.Client.GetAsync($"/api/v1/plugins/{scenario.PluginSlug}/builds");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var builds = await ReadJsonArrayAsync(listResponse);
        Assert.True(builds.Count >= 2);
        Assert.Equal(queuedBuildId, builds[0]["buildId"]!.Value<long>());
        Assert.Equal(scenario.FullBuildId.BuildId, builds[1]["buildId"]!.Value<long>());
        Assert.All(builds.Take(2).Select(token => token["state"]?.Value<string>()), state => Assert.False(string.IsNullOrWhiteSpace(state)));

        var releaseResponse = await scenario.Client.PostAsync(
            $"/api/v1/plugins/{scenario.PluginSlug}/versions/{scenario.Version}/release",
            JsonBody(new { }));
        Assert.Equal(HttpStatusCode.OK, releaseResponse.StatusCode);
        Assert.False(await conn.ExecuteScalarAsync<bool>(
            "SELECT pre_release FROM versions WHERE plugin_slug=@pluginSlug AND ver=@version",
            new { pluginSlug = scenario.PluginSlug, version = PluginVersion.Parse(scenario.Version).VersionParts }));

        var unreleaseResponse = await scenario.Client.PostAsync(
            $"/api/v1/plugins/{scenario.PluginSlug}/versions/{scenario.Version}/unrelease",
            null);
        Assert.Equal(HttpStatusCode.OK, unreleaseResponse.StatusCode);
        Assert.True(await conn.ExecuteScalarAsync<bool>(
            "SELECT pre_release FROM versions WHERE plugin_slug=@pluginSlug AND ver=@version",
            new { pluginSlug = scenario.PluginSlug, version = PluginVersion.Parse(scenario.Version).VersionParts }));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var removedEventTask = tester.GetService<EventAggregator>().WaitNext<BuildChanged>(
            e => e.FullBuildId.Equals(scenario.FullBuildId) && e.EventName == BuildStates.Removed.ToEventName(),
            cts.Token);

        var removeResponse = await scenario.Client.DeleteAsync($"/api/v1/plugins/{scenario.PluginSlug}/versions/{scenario.Version}");
        Assert.Equal(HttpStatusCode.OK, removeResponse.StatusCode);
        await removedEventTask;

        Assert.Equal(
            BuildStates.Removed.ToEventName(),
            await conn.ExecuteScalarAsync<string>(
                "SELECT state FROM builds WHERE plugin_slug=@pluginSlug AND id=@buildId",
                new { pluginSlug = scenario.PluginSlug, buildId = scenario.FullBuildId.BuildId }));
        Assert.False(await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS(SELECT 1 FROM versions WHERE plugin_slug=@pluginSlug AND ver=@version)",
            new { pluginSlug = scenario.PluginSlug, version = PluginVersion.Parse(scenario.Version).VersionParts }));
    }

    [Fact]
    public async Task ReleaseRejectsInvalidBuildState()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();

        var scenario = await CreatePublishedPluginScenarioAsync(tester);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await conn.UpdateBuild(scenario.FullBuildId, BuildStates.Failed, null);

        var response = await scenario.Client.PostAsync(
            $"/api/v1/plugins/{scenario.PluginSlug}/versions/{scenario.Version}/release",
            JsonBody(new { }));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = await ReadErrorsAsync(response);
        Assert.Contains(errors, error => error.Path == string.Empty && error.Message.Contains("failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReleaseAcceptsValidBase64SignatureAndPersistsProof()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();

        var scenario = await CreatePublishedPluginScenarioAsync(tester);
        var (keyPair, publicKey) = GpgTestData.CreateSigningKey();
        string manifestHash;
        await using (var conn = await tester.GetService<DBConnectionFactory>().Open())
        {
            Assert.True(await conn.SetPluginSettings(new PluginSlug(scenario.PluginSlug), new PluginSettings
            {
                RequireGPGSignatureForRelease = true
            }));
            await conn.SetAccountDetailSettings(new AccountSettings
            {
                GPGKey = new PgpKeyViewModel { PublicKey = publicKey }
            }, scenario.OwnerId);

            var manifest = await conn.QuerySingleAsync<string>(
                "SELECT manifest_info::text FROM builds WHERE plugin_slug = @pluginSlug AND id = @buildId",
                new { pluginSlug = scenario.PluginSlug, buildId = scenario.FullBuildId.BuildId });
            manifestHash = ManifestHelper.GetManifestHash(ManifestHelper.NiceJson(manifest), requiresGPGSignature: true);
        }

        var signature = GpgTestData.SignDetached(keyPair, Encoding.UTF8.GetBytes(manifestHash));
        using var response = await scenario.Client.PostAsync(
            $"/api/v1/plugins/{scenario.PluginSlug}/versions/{scenario.Version}/release",
            JsonBody(new ReleaseVersionRequest { Signature = Convert.ToBase64String(signature) }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var observer = await tester.GetService<DBConnectionFactory>().Open();
        var release = await observer.QuerySingleAsync<(bool PreRelease, string? SignerFingerprint)>(
            "SELECT pre_release, signatureproof->>'fingerprint' FROM versions WHERE plugin_slug = @pluginSlug AND ver = @version",
            new { pluginSlug = scenario.PluginSlug, version = PluginVersion.Parse(scenario.Version).VersionParts });
        Assert.False(release.PreRelease);
        Assert.Equal(Convert.ToHexString(keyPair.PublicKey.GetFingerprint()), release.SignerFingerprint);
    }

    [Fact]
    public async Task ReleaseRejectsMissingAndInvalidSignatures()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();

        var scenario = await CreatePublishedPluginScenarioAsync(tester);
        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        await conn.SetPluginSettings(new PluginSlug(scenario.PluginSlug), new PluginSettings
        {
            RequireGPGSignatureForRelease = true
        });

        var missingSignatureResponse = await scenario.Client.PostAsync(
            $"/api/v1/plugins/{scenario.PluginSlug}/versions/{scenario.Version}/release",
            JsonBody(new { }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingSignatureResponse.StatusCode);
        var missingErrors = await ReadErrorsAsync(missingSignatureResponse);
        Assert.Contains(missingErrors, error => error.Path == string.Empty && error.Message.Contains("required", StringComparison.OrdinalIgnoreCase));

        var invalidBase64Response = await scenario.Client.PostAsync(
            $"/api/v1/plugins/{scenario.PluginSlug}/versions/{scenario.Version}/release",
            JsonBody(new ReleaseVersionRequest { Signature = "not-base64" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidBase64Response.StatusCode);
        var invalidErrors = await ReadErrorsAsync(invalidBase64Response);
        Assert.Contains(invalidErrors, error => error.Path == nameof(ReleaseVersionRequest.Signature) && error.Message.Contains("base64", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReleaseRejectsOversizedSignatureBeforeVersionLookup()
    {
        await using var tester = Create();
        tester.ReuseDatabase = false;
        await tester.Start();

        var scenario = await CreatePublishedPluginScenarioAsync(tester);
        var releaseUrl = $"/api/v1/plugins/{scenario.PluginSlug}/versions/2.0.0.0/release";

        using var missingVersionResponse = await scenario.Client.PostAsync(
            releaseUrl, JsonBody(new ReleaseVersionRequest { Signature = "AA==" }));
        Assert.Equal(HttpStatusCode.NotFound, missingVersionResponse.StatusCode);

        var oversizedSignature = Convert.ToBase64String(new byte[GPGKeyService.MaxDetachedSignatureBytes + 1]);
        using var oversizedResponse = await scenario.Client.PostAsync(
            releaseUrl, JsonBody(new ReleaseVersionRequest { Signature = oversizedSignature }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, oversizedResponse.StatusCode);
        var oversizedErrors = await ReadErrorsAsync(oversizedResponse);
        Assert.Contains(oversizedErrors, error => error.Path == nameof(ReleaseVersionRequest.Signature) &&
            error.Message == GPGKeyService.DetachedSignatureTooLargeError);
    }

    private static StringContent JsonBody(object body)
    {
        return new StringContent(JsonConvert.SerializeObject(body, SerializerSettings), Encoding.UTF8, "application/json");
    }

    private static async Task<JArray> ReadJsonArrayAsync(HttpResponseMessage response)
    {
        return JArray.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<ValidationError[]> ReadErrorsAsync(HttpResponseMessage response)
    {
        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        return body["errors"]?.ToObject<ValidationError[]>(JsonSerializer.Create(SerializerSettings)) ?? [];
    }

    private async Task<TestScenario> CreatePublishedPluginScenarioAsync(ServerTester tester)
    {
        var email = $"api-{Guid.NewGuid():N}@example.com";
        const string password = "123456";
        var ownerId = await tester.CreateFakeUserAsync(email, password);
        var pluginSlug = "api-vl-" + Guid.NewGuid().ToString("N")[..8];
        var fullBuildId = await tester.CreatePublishedPluginAsync(ownerId, pluginSlug);

        await using var conn = await tester.GetService<DBConnectionFactory>().Open();
        var version = string.Join('.',
            await conn.QuerySingleAsync<int[]>("SELECT ver FROM versions WHERE plugin_slug=@pluginSlug", new { pluginSlug }));

        var client = tester.CreateHttpClient().SetBasicAuth(email, password);
        return new TestScenario(pluginSlug, version, fullBuildId, client, ownerId);
    }

    private sealed record TestScenario(
        string PluginSlug,
        string Version,
        FullBuildId FullBuildId,
        HttpClient Client,
        string OwnerId);
}
