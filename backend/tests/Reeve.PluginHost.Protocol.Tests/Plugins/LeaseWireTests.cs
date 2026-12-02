using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class LeaseWireTests
{
    private const string Instance = "0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68";

    public static TheoryData<string> Records => new(LeaseWireSamples.Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Records))]
    public void Every_lease_record_round_trips(string name)
    {
        var (value, info) = LeaseWireSamples.Entries()[name];

        var read = JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info);

        read.Should().BeOfType(value.GetType());
        read.Should().BeEquivalentTo(value, options => options.ComparingRecordsByMembers());
    }

    [Fact]
    public void A_typed_holder_command_keeps_the_kind_of_every_value()
    {
        var (value, info) = LeaseWireSamples.Entries()["HolderTypedCommandRequest/populated"];
        var request = (HolderTypedCommandRequest)value;

        var read = (HolderTypedCommandRequest)JsonSerializer.Deserialize(JsonSerializer.Serialize(request, info), info)!;

        read.Command.Values.Select(item => item.Kind).Should().Equal(request.Command.Values.Select(item => item.Kind));
    }

    [Fact]
    public void A_response_without_a_lease_carries_no_id()
    {
        var info = PoolLeaseJson.Default.LeaseAcquireResponse;

        var read = JsonSerializer.Deserialize(JsonSerializer.Serialize(new LeaseAcquireResponse(null, 0), info), info)!;

        read.LeaseId.Should().BeNull();
        read.ValidForMs.Should().Be(0);
    }

    [Theory]
    [InlineData("{\"leaseId\":null}")]
    [InlineData("{\"validForMs\":0}")]
    public void A_missing_member_is_refused(string json)
    {
        var act = () => JsonSerializer.Deserialize(json, PoolLeaseJson.Default.LeaseAcquireResponse);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_missing_list_is_refused()
    {
        var act = () => JsonSerializer.Deserialize($"{{\"instanceId\":\"{Instance}\"}}", PoolLeaseJson.Default.LeaseCheckRequest);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_null_for_a_non_nullable_member_is_refused()
    {
        Refused($"{{\"instanceId\":\"{Instance}\",\"resourceId\":null}}", PoolLeaseJson.Default.LeaseAcquireRequest);
        Refused($"{{\"instanceId\":\"{Instance}\",\"leaseIds\":null}}", PoolLeaseJson.Default.LeaseCheckRequest);
        Refused($"{{\"instanceId\":\"{Instance}\",\"leaseId\":null}}", PoolLeaseJson.Default.LeaseReleaseRequest);
        Refused($"{{\"held\":null}}", PoolLeaseJson.Default.LeaseCheckResponse);
        Refused($"{{\"held\":[{{\"leaseId\":null,\"validForMs\":1000}}]}}", PoolLeaseJson.Default.LeaseCheckResponse);
    }

    private static void Refused<T>(string json, JsonTypeInfo<T> info)
    {
        var act = () => JsonSerializer.Deserialize(json, info);

        act.Should().Throw<JsonException>();
    }
}
