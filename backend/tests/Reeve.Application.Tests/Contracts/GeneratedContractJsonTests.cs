using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Xunit;

namespace Reeve.Application.Tests.Contracts;

public sealed class GeneratedContractJsonTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("""{"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":"auto"}""")]
    [InlineData("""{"quickAction":"auto","stateLine":["power","brightness"],"visibility":"auto","presentsAs":"auto"}""")]
    [InlineData("""{"quickAction":"auto","stateLine":[],"visibility":"auto","presentsAs":"auto"}""")]
    public void A_tile_state_line_round_trips_unchanged(string json)
    {
        var read = JsonSerializer.Deserialize<BasicTilePreferencesDto>(json, Web)!;

        JsonSerializer.Serialize(read, Web).Should().Be(json);
    }

    [Fact]
    public async Task A_state_line_key_list_reads_whole_from_a_stream_with_a_tiny_buffer()
    {
        var json = """{"quickAction":"auto","stateLine":["power","brightness","colorTemperature"],"visibility":"auto"}""";
        var tiny = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultBufferSize = 16 };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var read = await JsonSerializer.DeserializeAsync<BasicTilePreferencesDto>(stream, tiny);

        read!.StateLine.CapabilityKeys.Should().Equal("power", "brightness", "colorTemperature");
    }

    [Theory]
    [InlineData("""{"quickAction":"auto","stateLine":["power",7],"visibility":"auto"}""")]
    [InlineData("""{"quickAction":"auto","stateLine":["power",null],"visibility":"auto"}""")]
    [InlineData("""{"quickAction":"auto","stateLine":"manual","visibility":"auto"}""")]
    public void A_state_line_that_is_neither_auto_nor_a_key_list_is_refused(string json)
    {
        var read = () => JsonSerializer.Deserialize<BasicTilePreferencesDto>(json, Web);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_capability_descriptor_is_stored_as_plain_reflection_stored_it()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("power", CapabilityKind.Toggle, true, "Power"),
            new CapabilityAvailability("brightness", CapabilityKind.Number, true, "Brightness", Unit: "%", Min: 0, Max: 100, Step: 1)
            {
                Options = [new CapabilityOption("dim", "src-1", ["low"])],
            },
            new CapabilityAvailability("outlet", CapabilityKind.Channel, true, "Outlets",
                ChannelLabels: [new ChannelLabel(1, "Left")])
            {
                Channels = [new ChannelDeclaration(1, "ch-1", "Left")],
            },
        ]);
        var reflection = new JsonSerializerOptions(CapabilityDescriptorSerialization.Options)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };

        var stored = JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);

        stored.Should().Be(JsonSerializer.Serialize(descriptor, reflection));
        using var document = JsonDocument.Parse(stored);
        CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(document).Should().BeEquivalentTo(descriptor);
    }

    [Fact]
    public void A_descriptor_with_a_capability_kind_this_build_lacks_keeps_the_capabilities_it_can_read()
    {
        using var document = JsonDocument.Parse(
            """{"deviceType":1,"capabilities":[{"key":"power","kind":0,"controllable":true,"label":"Power"},{"key":"x","kind":9999,"controllable":false,"label":"X"}]}""");

        var read = CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(document);

        read!.Capabilities.Select(c => c.Key).Should().Equal("power");
    }
}
