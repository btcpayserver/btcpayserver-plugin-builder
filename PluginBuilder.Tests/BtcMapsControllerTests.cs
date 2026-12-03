using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PluginBuilder.APIModels;
using PluginBuilder.Controllers;
using PluginBuilder.DataModels;
using PluginBuilder.Services;
using Xunit;

namespace PluginBuilder.Tests;

public class BtcMapsControllerTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "directory-not-configured")]
    [InlineData(true, "directory-upstream-failed")]
    [InlineData(true, "directory-upstream-timeout")]
    public async Task Submit_ReturnsBtcMapResultWhenDirectoryIsUnavailable(bool submitToDirectory, string? expectedSkip)
    {
        using var clients = CreateClients(
            directory: _ => expectedSkip switch
            {
                "directory-upstream-failed" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "directory-upstream-timeout" => throw new TaskCanceledException(),
                _ => throw new InvalidOperationException("Unexpected directory request.")
            },
            btcMap: AcceptBtcMapSubmission);
        var directoryConfigured = expectedSkip is "directory-upstream-failed" or "directory-upstream-timeout";
        var controller = CreateController(clients, directoryConfigured);

        var result = await controller.Submit(MakeRequest(submitToDirectory, submitToBtcMap: true), CancellationToken.None);

        var response = Assert.IsType<BtcMapsSubmitResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(42L, response.BtcMap?.Id);
        if (expectedSkip is null)
            Assert.Null(response.Directory);
        else
            Assert.Equal(expectedSkip, Assert.IsType<BtcMapsDirectoryResult>(response.Directory).Skipped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Submit_ContinuesToBtcMapWhenOnlyDirectoryFieldsAreInvalid(bool directoryConfigured)
    {
        const string website = "http://goodshop.example";
        string? btcMapBody = null;
        using var clients = CreateClients(
            directory: _ => throw new InvalidOperationException("Unexpected directory request."),
            btcMap: async submission =>
            {
                btcMapBody = await submission.Content!.ReadAsStringAsync();
                return await AcceptBtcMapSubmission(submission);
            });
        var controller = CreateController(clients, directoryConfigured);
        var request = MakeRequest(submitToDirectory: true, submitToBtcMap: true);
        request.Url = website;

        var result = await controller.Submit(request, CancellationToken.None);

        var response = Assert.IsType<BtcMapsSubmitResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(42L, response.BtcMap?.Id);
        Assert.Equal("directory-validation-failed", response.Directory?.Skipped);

        Assert.NotNull(btcMapBody);
        using var payload = JsonDocument.Parse(btcMapBody);
        var extraFields = payload.RootElement.GetProperty("params").GetProperty("extra_fields");
        Assert.True(extraFields.TryGetProperty("website", out var submittedWebsite), "BTC Map payload is missing the website.");
        Assert.Equal(website, submittedWebsite.GetString());
    }

    [Theory]
    [InlineData(false, nameof(BtcMapsSubmitRequest.Url))]
    [InlineData(true, nameof(BtcMapsSubmitRequest.Lat))]
    public async Task Submit_RejectsInvalidFieldsForRequiredDestination(bool submitToBtcMap, string field)
    {
        using var clients = CreateClients(
            directory: _ => throw new InvalidOperationException("Unexpected directory request."),
            btcMap: _ => throw new InvalidOperationException("Unexpected BTC Map request."));
        var controller = CreateController(clients, directoryConfigured: true);
        var request = MakeRequest(submitToDirectory: true, submitToBtcMap);
        request.Url = "http://goodshop.example";
        request.Lat = null;

        var result = await controller.Submit(request, CancellationToken.None);

        var error = Assert.IsType<BadRequestObjectResult>(result);
        var errors = JsonSerializer.SerializeToElement(error.Value).GetProperty("errors").EnumerateArray();
        Assert.Equal(field, Assert.Single(errors).GetProperty(nameof(ValidationError.Path)).GetString());
    }

    [Fact]
    public async Task Submit_ReturnsThePrAndBtcMapResultWhenBothDestinationsSucceed()
    {
        using var clients = CreateClients(
            directory: request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/repos/test/directory") => JsonResponse("""{"default_branch":"main"}"""),
                ("GET", "/repos/test/directory/contents/src/data/merchants.json") =>
                    JsonResponse("""{"content":"W10=","sha":"file-sha"}"""),
                ("GET", "/repos/test/directory/git/ref/heads/main") => JsonResponse("""{"object":{"sha":"base-sha"}}"""),
                ("POST", "/repos/test/directory/git/refs") => JsonResponse("{}"),
                ("PUT", "/repos/test/directory/contents/src/data/merchants.json") => JsonResponse("{}"),
                ("POST", "/repos/test/directory/pulls") =>
                    JsonResponse("""{"html_url":"https://directory.example/pull/19","number":19}"""),
                _ => throw new InvalidOperationException("Unexpected directory request.")
            },
            btcMap: AcceptBtcMapSubmission);
        var controller = CreateController(clients, directoryConfigured: true);

        var result = await controller.Submit(MakeRequest(submitToDirectory: true, submitToBtcMap: true), CancellationToken.None);

        var response = Assert.IsType<BtcMapsSubmitResponse>(Assert.IsType<OkObjectResult>(result).Value);
        var directory = Assert.IsType<BtcMapsDirectoryResult>(response.Directory);
        Assert.Equal("https://directory.example/pull/19", directory.PrUrl);
        Assert.Equal(19, directory.PrNumber);
        Assert.Null(directory.Skipped);
        Assert.Equal(42L, response.BtcMap?.Id);
    }

    [Fact]
    public async Task Submit_RejectsDirectoryOnlyRequestWhenDirectoryIsUnconfigured()
    {
        using var clients = CreateClients(
            directory: _ => throw new InvalidOperationException("Unexpected directory request."),
            btcMap: _ => throw new InvalidOperationException("Unexpected BTC Map request."));
        var controller = CreateController(clients);

        var result = await controller.Submit(MakeRequest(submitToDirectory: true, submitToBtcMap: false), CancellationToken.None);

        AssertError(result, 503, "directory-not-configured");
    }

    [Fact]
    public async Task Submit_ReturnsBtcMapErrorWhenBothDestinationsFail()
    {
        using var clients = CreateClients(
            directory: _ => throw new InvalidOperationException("Unexpected directory request."),
            btcMap: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        var controller = CreateController(clients);

        var result = await controller.Submit(MakeRequest(submitToDirectory: true, submitToBtcMap: true), CancellationToken.None);

        AssertError(result, 502, "btcmap-upstream-failed");
    }

    private static void AssertError(IActionResult result, int statusCode, string code)
    {
        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(statusCode, error.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(error.Value).GetProperty("error").GetString());
    }

    private static BtcMapsSubmitRequest MakeRequest(bool submitToDirectory, bool submitToBtcMap) => new()
    {
        Name = "Good Shop",
        Url = "https://goodshop.example",
        Description = "A very good shop.",
        Type = "merchants",
        Lat = 48.86,
        Lon = 2.35,
        Category = "shop",
        ExternalId = "goodshop",
        SubmitToDirectory = submitToDirectory,
        SubmitToBtcMap = submitToBtcMap
    };

    private static BtcMapsController CreateController(IServiceProvider clients, bool directoryConfigured = false)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCMAPS:BtcMapImportToken"] = "test-btcmap-token",
            ["BTCMAPS:DirectoryGithubToken"] = directoryConfigured ? "test-directory-token" : null,
            ["BTCMAPS:DirectoryRepo"] = "test/directory"
        }).Build();
        var service = new BtcMapsService(settings, clients.GetRequiredService<IHttpClientFactory>(), NullLogger<BtcMapsService>.Instance);
        return new BtcMapsController(service, NullLogger<BtcMapsController>.Instance);
    }

    private static ServiceProvider CreateClients(
        Func<HttpRequestMessage, HttpResponseMessage> directory,
        Func<HttpRequestMessage, Task<HttpResponseMessage>> btcMap)
    {
        var services = new ServiceCollection();
        services.AddHttpClient(HttpClientNames.BtcMapsDirectory, client => client.BaseAddress = new Uri("https://directory.example/"))
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request => Task.FromResult(directory(request))));
        services.AddHttpClient(HttpClientNames.BtcMap)
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(btcMap));
        return services.BuildServiceProvider();
    }

    private static Task<HttpResponseMessage> AcceptBtcMapSubmission(HttpRequestMessage request)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        return Task.FromResult(JsonResponse("""{"result":{"id":42}}"""));
    }

    private static HttpResponseMessage JsonResponse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }
}
