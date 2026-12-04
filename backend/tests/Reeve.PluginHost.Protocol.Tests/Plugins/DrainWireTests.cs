using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class DrainWireTests
{
    [Fact]
    public void No_drain_record_prints_its_bytes()
    {
        var holders = new[] { typeof(DrainState), typeof(DrainRestoreRequest) };
        var marker = Convert.ToHexString(DrainWireSamples.Marker);
        var printed = DrainWireSamples.Entries().Values.Where(entry => holders.Contains(entry.Value.GetType())).Select(entry => entry.Value.ToString()!).ToList();

        printed.Should().HaveCount(5);
        printed.Should().OnlyContain(text => !text.Contains(marker, StringComparison.OrdinalIgnoreCase) && !text.Contains(Convert.ToBase64String(DrainWireSamples.Marker), StringComparison.Ordinal) && !text.Contains("secret-drain", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains($"StateLength = {DrainWireSamples.Marker.Length}", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("StateLength = none", StringComparison.Ordinal));
    }

    [Fact]
    public void A_state_crosses_as_the_exact_bytes_and_an_absent_state_stays_absent()
    {
        foreach (var label in new[] { "DrainState/populated", "DrainState/empty", "DrainState/absent" })
        {
            var (value, info) = DrainWireSamples.Entries()[label];

            var back = (DrainState)JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)!;

            if (((DrainState)value).State is null)
            {
                back.State.Should().BeNull(label);
            }
            else
            {
                back.State.Should().Equal(((DrainState)value).State, label);
            }
        }
    }

    [Fact]
    public void A_restore_request_crosses_with_the_exact_bytes()
    {
        var (value, info) = DrainWireSamples.Entries()["DrainRestoreRequest/populated"];

        var back = (DrainRestoreRequest)JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)!;

        back.InstanceId.Should().Be(((DrainRestoreRequest)value).InstanceId);
        back.State.Should().Equal(((DrainRestoreRequest)value).State);
    }
}
