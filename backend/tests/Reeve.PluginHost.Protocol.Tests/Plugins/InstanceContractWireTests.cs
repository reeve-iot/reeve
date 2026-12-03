using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class InstanceContractWireTests
{
    public static TheoryData<string> Records => new(InstanceContractWireSamples.Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Records))]
    public void Every_instance_contract_record_round_trips(string name)
    {
        var (value, info) = InstanceContractWireSamples.Entries()[name];

        var written = JsonSerializer.Serialize(value, info);

        var read = JsonSerializer.Deserialize(written, info);

        read.Should().BeOfType(value.GetType());
        JsonSerializer.Serialize(read, info).Should().Be(written);
    }

    [Fact]
    public void Diagnostics_values_keep_their_nesting_across_the_wire()
    {
        var (value, info) = InstanceContractWireSamples.Entries()["DiagnosticsData/populated"];

        var read = (Reeve.PluginHost.Protocol.Plugins.DiagnosticsData)JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)!;

        read.Values["nested"].GetProperty("items")[0].GetProperty("name").GetString().Should().Be("a");
        read.Values["none"].ValueKind.Should().Be(JsonValueKind.Null);
    }
}
