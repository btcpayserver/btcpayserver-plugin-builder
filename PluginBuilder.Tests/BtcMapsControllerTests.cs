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
    [InlineData(false, "https://goodshop.example", "A very good shop.", null)]
    [InlineData(true, "http://goodshop.example", "A very good shop.", "directory-validation-failed")]
    [InlineData(true, "https://goodshop.example", null, "directory-validation-failed")]
    public async Task Submit_SendsOnlyToBtcMapWhenDirectoryIsOptedOutOrInvalid(
        bool submitToDirectory, string website, string? description, string? expectedSkip)
    {
        var directoryCalls = 0;
        using var clients = CreateClients(
            directory: _ =>
            {
                directoryCalls++;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            },
            btcMap: AcceptBtcMapSubmission);
        var controller = CreateController(clients, directoryConfigured: true);
        var request = MakeRequest(submitToDirectory, submitToBtcMap: true);
        request.Url = website;
        request.Description = description;

        var result = await controller.Submit(request, CancellationToken.None);

        var response = Assert.IsType<BtcMapsSubmitResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(42L, response.BtcMap?.Id);
        Assert.Equal(0, directoryCalls);
        Assert.Equal(submitToDirectory, response.Directory is not null);
        Assert.Equal(expectedSkip, response.Directory?.Skipped);
    }

    [Theory]
    [InlineData(false, false, "https://goodshop.example", false, "body")]
    [InlineData(true, false, "http://goodshop.example", false, nameof(BtcMapsSubmitRequest.Url))]
    [InlineData(true, true, "https://goodshop.example", true, nameof(BtcMapsSubmitRequest.Lat))]
    [InlineData(true, true, "https://bad host.example", false, nameof(BtcMapsSubmitRequest.Url))]
    [InlineData(true, true, "ftp://goodshop.example", false, nameof(BtcMapsSubmitRequest.Url))]
    public async Task Submit_RejectsInvalidFieldsForSelectedDestination(
        bool submitToDirectory, bool submitToBtcMap, string website, bool missingLatitude, string field)
    {
        using var clients = CreateClients(
            directory: _ => throw new InvalidOperationException("Unexpected directory request."),
            btcMap: _ => throw new InvalidOperationException("Unexpected BTC Map request."));
        var controller = CreateController(clients, directoryConfigured: true);
        var request = MakeRequest(submitToDirectory, submitToBtcMap);
        request.Url = website;
        if (missingLatitude)
            request.Lat = null;

        var result = await controller.Submit(request, CancellationToken.None);

        var error = Assert.IsType<BadRequestObjectResult>(result);
        var errors = JsonSerializer.SerializeToElement(error.Value).GetProperty("errors").EnumerateArray();
        Assert.Equal(field, Assert.Single(errors).GetProperty(nameof(ValidationError.Path)).GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Submit_ReturnsDirectoryPrAndAnyRequestedBtcMapId(bool submitToBtcMap)
    {
        var btcMapSubmitted = false;
        using var clients = CreateClients(
            directory: request =>
            {
                Assert.Equal(submitToBtcMap, btcMapSubmitted);
                return (request.Method.Method, request.RequestUri!.AbsolutePath) switch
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
                };
            },
            btcMap: request =>
            {
                btcMapSubmitted = true;
                return AcceptBtcMapSubmission(request);
            });
        var controller = CreateController(clients, directoryConfigured: true);

        var result = await controller.Submit(new BtcMapsSubmitRequest
        {
            Name = "Good Shop",
            Url = "https://goodshop.example",
            Description = "A very good shop.",
            Type = "merchants",
            SubmitToBtcMap = submitToBtcMap,
            Lat = 48.86,
            Lon = 2.35,
            Category = "shop",
            ExternalId = "goodshop"
        }, CancellationToken.None);

        var response = Assert.IsType<BtcMapsSubmitResponse>(Assert.IsType<OkObjectResult>(result).Value);
        var directory = Assert.IsType<BtcMapsDirectoryResult>(response.Directory);
        Assert.Equal("https://directory.example/pull/19", directory.PrUrl);
        Assert.Equal(19, directory.PrNumber);
        Assert.Null(directory.Skipped);
        Assert.Equal(submitToBtcMap ? 42L : (long?)null, response.BtcMap?.Id);
        Assert.Equal(submitToBtcMap, btcMapSubmitted);
    }

    [Theory]
    [InlineData(503, "directory-not-configured")]
    [InlineData(502, "directory-upstream-failed")]
    [InlineData(504, "directory-upstream-timeout")]
    public async Task Submit_ReturnsDirectoryErrorForDirectoryOnlyRequest(int status, string code)
    {
        using var clients = CreateClients(
            directory: _ => RejectDirectorySubmission(status),
            btcMap: _ => throw new InvalidOperationException("Unexpected BTC Map request."));
        var controller = CreateController(clients, directoryConfigured: status != 503);

        var result = await controller.Submit(MakeRequest(submitToDirectory: true, submitToBtcMap: false), CancellationToken.None);

        AssertError(result, status, code);
    }

    [Theory]
    [InlineData(503, "directory-not-configured")]
    [InlineData(502, "directory-upstream-failed")]
    [InlineData(504, "directory-upstream-timeout")]
    public async Task Submit_PreservesBtcMapIdWhenDirectoryFails(int status, string code)
    {
        var directoryCalls = 0;
        using var clients = CreateClients(
            directory: _ =>
            {
                directoryCalls++;
                return RejectDirectorySubmission(status);
            },
            btcMap: AcceptBtcMapSubmission);
        var controller = CreateController(clients, directoryConfigured: status != 503);

        var result = await controller.Submit(MakeRequest(submitToDirectory: true, submitToBtcMap: true), CancellationToken.None);

        var response = Assert.IsType<BtcMapsSubmitResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(42L, response.BtcMap?.Id);
        Assert.Equal(code, Assert.IsType<BtcMapsDirectoryResult>(response.Directory).Skipped);
        Assert.Equal(status == 503 ? 0 : 1, directoryCalls);
    }

    [Fact]
    public async Task Submit_ReturnsBtcMapErrorWhenDirectoryIsAlsoRequested()
    {
        var directoryCalls = 0;
        using var clients = CreateClients(
            directory: _ =>
            {
                directoryCalls++;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            },
            btcMap: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        var controller = CreateController(clients, directoryConfigured: true);

        var result = await controller.Submit(MakeRequest(submitToDirectory: true, submitToBtcMap: true), CancellationToken.None);

        AssertError(result, 502, "btcmap-upstream-failed");
        Assert.Equal(0, directoryCalls);
    }

    private static HttpResponseMessage RejectDirectorySubmission(int status) => status switch
    {
        502 => new HttpResponseMessage(HttpStatusCode.NotFound),
        504 => throw new TaskCanceledException(),
        _ => throw new InvalidOperationException("Unexpected directory request.")
    };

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

    private static BtcMapsController CreateController(IServiceProvider clients, bool directoryConfigured)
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
