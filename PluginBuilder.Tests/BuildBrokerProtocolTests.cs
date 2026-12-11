using System.Text.Json;
using System.Text.Json.Nodes;
using PluginBuilder.Builds.BuildBroker;
using Xunit;

namespace PluginBuilder.Tests;

public class BuildBrokerProtocolTests
{
    private const int MaximumDepth = 32;

    [Fact]
    public void ParseMetadataObjectAcceptsMaximumDepth()
    {
        using var atLimit = BuildBrokerProtocol.ParseMetadataObject(CreateNestedObject(MaximumDepth));
        Assert.Equal(JsonValueKind.Object, atLimit.RootElement.ValueKind);
    }

    [Fact]
    public void ParseMetadataObjectRejectsDepthAboveLimit()
    {
        var json = CreateMetadataAboveDepthLimit();
        Assert.ThrowsAny<JsonException>(() => BuildBrokerProtocol.ParseMetadataObject(json));
    }

    internal static string CreateMetadataAboveDepthLimit() => CreateNestedObject(MaximumDepth + 1);

    private static string CreateNestedObject(int depth)
    {
        var metadata = new JsonObject();
        for (var level = 1; level < depth; level++)
            metadata = new JsonObject { ["nested"] = metadata };

        return metadata.ToJsonString();
    }
}
