using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginHost.Protocol.Plugins;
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
    public void No_onboarding_or_endpoint_record_prints_a_passcode_a_dataset_a_body_or_a_header_value()
    {
        var holders = new[]
        {
            typeof(ThreadDatasetWire), typeof(OnboardingContextWire), typeof(OnboardingResultWire), typeof(OnboardingCompleteRequest),
            typeof(HttpRequestWire), typeof(HttpHandleRequest), typeof(HttpResponseWire),
        };

        var printed = InstanceContractWireSamples.Entries().Values.Where(entry => holders.Contains(entry.Value.GetType())).Select(entry => entry.Value.ToString()!).ToList();

        printed.Should().HaveCountGreaterThanOrEqualTo(holders.Length);
        printed.Should().OnlyContain(text => !text.Contains(InstanceContractWireSamples.Marker, StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("Method = POST", StringComparison.Ordinal) && text.Contains("x-one", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("Status = 201", StringComparison.Ordinal) && text.Contains("accept", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_commission_status_of_the_sdk_has_a_mirror_that_maps_back()
    {
        var sdk = Enum.GetValues<CommissionStatus>();

        var mapped = sdk.Select(status => OnboardingWireMapping.ToSdk(OnboardingWireMapping.ToWire(status))).ToList();

        mapped.Should().Equal(sdk);
        Enum.GetNames<CommissionStatusWire>().Should().BeEquivalentTo(Enum.GetNames<CommissionStatus>());
    }

    [Fact]
    public void An_onboarding_result_and_context_survive_the_mapping_unchanged()
    {
        var result = new OnboardingResult(new NetworkLocation("192.0.2.10", 5540), "pass", new DeviceDescriptor(1, 2, 3));
        var context = new OnboardingContext { Thread = new ThreadOperationalDataset("tlv", "agent") };

        OnboardingWireMapping.ToSdk(OnboardingWireMapping.ToWire(result)).Should().Be(result);
        OnboardingWireMapping.ToSdk(OnboardingWireMapping.ToWire(context)).Should().Be(context);
        OnboardingWireMapping.ToSdk(OnboardingWireMapping.ToWire(new OnboardingContext())).Thread.Should().BeNull();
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
