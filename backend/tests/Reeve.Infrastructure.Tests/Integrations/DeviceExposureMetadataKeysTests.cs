using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Integrations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class DeviceExposureMetadataKeysTests
{
    [Fact]
    public void A_plugin_write_drops_the_owner_keys_and_keeps_every_other_key()
    {
        using var doc = JsonDocument.Parse("""{"zone":"hall","matterBridgeName":"x","matterBridgeOnOffKind":"light","isExposed":true}""");

        var stored = DeviceExposureMetadataKeys.ForPluginWrite(doc);

        using var parsed = JsonDocument.Parse(stored!);
        parsed.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["zone"]);
    }

    [Fact]
    public void A_null_document_stays_null_so_the_plugin_keys_are_cleared()
    {
        DeviceExposureMetadataKeys.ForPluginWrite(null).Should().BeNull();
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("\"text\"")]
    [InlineData("3")]
    public void A_document_that_is_not_an_object_is_stored_whole_and_read_back_as_written(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var stored = DeviceExposureMetadataKeys.ForPluginWrite(doc);

        using var storedDoc = JsonDocument.Parse(stored!);
        using var read = DeviceExposureMetadataKeys.ForPluginRead(storedDoc);
        read!.RootElement.GetRawText().Should().Be(json);
    }

    [Fact]
    public void A_json_null_clears_the_plugin_keys_like_a_null_document()
    {
        using var doc = JsonDocument.Parse("null");

        DeviceExposureMetadataKeys.ForPluginWrite(doc).Should().BeNull();
    }

    [Fact]
    public void A_stored_blob_with_other_plugin_keys_is_read_back_as_it_is()
    {
        using var stored = JsonDocument.Parse("""{"$document":[1],"zone":"hall"}""");

        DeviceExposureMetadataKeys.ForPluginRead(stored).Should().BeSameAs(stored);
    }

    [Fact]
    public void A_plugin_object_cannot_forge_the_wrapper_key()
    {
        using var doc = JsonDocument.Parse("""{"$document":[1],"zone":"hall"}""");

        var stored = DeviceExposureMetadataKeys.ForPluginWrite(doc);

        using var parsed = JsonDocument.Parse(stored!);
        parsed.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(["zone"]);
    }
}
