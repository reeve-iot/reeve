using System.Text.Json;
using AwesomeAssertions;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class MembershipWireTests
{
    [Fact]
    public void A_membership_table_read_keeps_every_entry_field_and_etag_through_json()
    {
        var first = SiloAddress.New(System.Net.IPAddress.Parse("10.1.2.3"), 11111, 7);
        var second = SiloAddress.New(System.Net.IPAddress.Parse("10.1.2.4"), 11111, 8);
        var started = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var entry = new MembershipEntry
        {
            SiloAddress = first,
            Status = SiloStatus.Active,
            SuspectTimes = [Tuple.Create(second, started.AddSeconds(5))],
            ProxyPort = 30000,
            HostName = "garage-1",
            SiloName = "silo-a",
            RoleName = "pool",
            UpdateZone = 2,
            FaultZone = 3,
            StartTime = started,
            IAmAliveTime = started.AddMinutes(1),
        };
        var data = new MembershipTableData([Tuple.Create(entry, "etag-9")], new TableVersion(4, "version-4"));

        var wire = JsonSerializer.Serialize(MembershipDataWire.From(data), PoolClusterJson.Default.MembershipDataWire);
        var restored = JsonSerializer.Deserialize(wire, PoolClusterJson.Default.MembershipDataWire)!.ToData();

        restored.Version.Should().Be(new TableVersion(4, "version-4"));
        var (row, etag) = restored.Members.Should().ContainSingle().Which;
        etag.Should().Be("etag-9");
        row.SiloAddress.Should().Be(first);
        row.Status.Should().Be(SiloStatus.Active);
        row.SuspectTimes.Should().Equal(entry.SuspectTimes);
        (row.ProxyPort, row.HostName, row.SiloName, row.RoleName, row.UpdateZone, row.FaultZone)
            .Should().Be((30000, "garage-1", "silo-a", "pool", 2, 3));
        (row.StartTime, row.IAmAliveTime).Should().Be((started, started.AddMinutes(1)));
    }

    [Fact]
    public void An_entry_without_suspects_stays_without_suspects()
    {
        var entry = new MembershipEntry
        {
            SiloAddress = SiloAddress.New(System.Net.IPAddress.Loopback, 11111, 1),
            Status = SiloStatus.Joining,
            SuspectTimes = null,
            StartTime = DateTime.UtcNow,
            IAmAliveTime = DateTime.UtcNow,
        };

        MembershipEntryWire.From(entry).ToEntry().SuspectTimes.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("nonsense")]
    [InlineData("10.1.2.3")]
    public void A_silo_address_that_is_not_one_is_refused_as_a_malformed_request(string text)
    {
        var parse = () => MembershipWireParsing.Silo(text);

        parse.Should().Throw<PoolClusterWireException>();
    }

    [Fact]
    public void A_silo_address_survives_its_own_parsable_form()
    {
        var silo = SiloAddress.New(System.Net.IPAddress.Parse("10.1.2.3"), 11111, 7);

        MembershipWireParsing.Silo(silo.ToParsableString()).Should().Be(silo);
    }
}
