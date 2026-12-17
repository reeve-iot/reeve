using System.Net;
using AwesomeAssertions;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClusterMembershipTests
{
    private readonly PoolClusterRig rig;

    public PoolClusterMembershipTests(ReeveApiFactory factory)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory);
    }

    [Fact]
    public async Task A_membership_cycle_through_the_http_table_round_trips_against_the_real_endpoints()
    {
        var pool = await rig.DeployAsync();
        var table = pool.Membership;
        await table.InitializeMembershipTable(true);
        var silo = NewSilo(1);
        var entry = EntryOf(silo, SiloStatus.Joining);

        var empty = await table.ReadAll();
        (await table.InsertRow(entry, empty.Version.Next())).Should().BeTrue();
        (await table.InsertRow(entry, empty.Version.Next())).Should().BeFalse("the row exists and the version is stale");
        var inserted = await table.ReadAll();
        var (insertedEntry, insertedEtag) = inserted.Members.Should().ContainSingle().Which;
        insertedEntry.SiloAddress.Should().Be(silo);
        insertedEntry.Status.Should().Be(SiloStatus.Joining);
        insertedEntry.HostName.Should().Be("garage-1");

        insertedEntry.Status = SiloStatus.Active;
        (await table.UpdateRow(insertedEntry, insertedEtag, inserted.Version.Next())).Should().BeTrue();
        (await table.UpdateRow(insertedEntry, insertedEtag, inserted.Version.Next())).Should().BeFalse("the etag is stale");

        var alive = DateTime.UtcNow.AddMinutes(5);
        insertedEntry.IAmAliveTime = alive;
        await table.UpdateIAmAlive(insertedEntry);

        var final = await table.ReadAll();
        var (finalEntry, _) = final.Members.Should().ContainSingle().Which;
        finalEntry.Status.Should().Be(SiloStatus.Active);
        finalEntry.IAmAliveTime.Should().BeCloseTo(alive, TimeSpan.FromMilliseconds(5));
        var row = await table.ReadRow(silo);
        row.Members.Should().ContainSingle().Which.Item1.SiloAddress.Should().Be(silo);
    }

    [Fact]
    public async Task A_pool_reads_and_writes_only_the_rows_of_its_own_cluster()
    {
        var garage = await rig.DeployAsync();
        var orchard = await rig.DeployAsync();
        await garage.Membership.InitializeMembershipTable(true);
        await orchard.Membership.InitializeMembershipTable(true);
        var garageSilo = NewSilo(1);
        var orchardSilo = NewSilo(2);
        var garageVersion = (await garage.Membership.ReadAll()).Version;
        var orchardVersion = (await orchard.Membership.ReadAll()).Version;

        (await garage.Membership.InsertRow(EntryOf(garageSilo, SiloStatus.Active), garageVersion.Next())).Should().BeTrue();
        (await orchard.Membership.InsertRow(EntryOf(orchardSilo, SiloStatus.Active), orchardVersion.Next())).Should().BeTrue();

        (await garage.Membership.ReadAll()).Members.Select(member => member.Item1.SiloAddress).Should().Equal(garageSilo);
        (await orchard.Membership.ReadAll()).Members.Select(member => member.Item1.SiloAddress).Should().Equal(orchardSilo);
        (await garage.Membership.ReadRow(orchardSilo)).Members.Should().BeEmpty("a silo of another cluster is not a row of this one");
    }

    [Fact]
    public async Task A_cluster_id_in_the_request_is_ignored_and_the_row_lands_in_the_cluster_of_the_token()
    {
        var garage = await rig.DeployAsync();
        var orchard = await rig.DeployAsync();
        await garage.Membership.InitializeMembershipTable(true);
        await orchard.Membership.InitializeMembershipTable(true);
        var silo = NewSilo(3);
        var version = (await garage.Membership.ReadAll()).Version.Next();
        var forged = System.Text.Json.JsonSerializer.Serialize(
            new
            {
                clusterId = orchard.Id,
                serviceId = orchard.Id,
                entry = MembershipEntryWire.From(EntryOf(silo, SiloStatus.Active)),
                version = TableVersionWire.From(version),
            },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        using var response = await rig.RawPostAsync(PoolClusterRoutes.MembershipInsert, garage.Token, forged);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await garage.Membership.ReadAll()).Members.Select(member => member.Item1.SiloAddress).Should().Equal(silo);
        (await orchard.Membership.ReadAll()).Members.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_that_names_another_cluster_deletes_the_rows_of_the_cluster_of_the_token_only()
    {
        var garage = await rig.DeployAsync();
        var orchard = await rig.DeployAsync();
        await garage.Membership.InitializeMembershipTable(true);
        await orchard.Membership.InitializeMembershipTable(true);
        var orchardSilo = NewSilo(4);
        var orchardVersion = (await orchard.Membership.ReadAll()).Version;
        (await orchard.Membership.InsertRow(EntryOf(orchardSilo, SiloStatus.Active), orchardVersion.Next())).Should().BeTrue();

        await garage.Membership.DeleteMembershipTableEntries(orchard.Id);

        (await orchard.Membership.ReadAll()).Members.Select(member => member.Item1.SiloAddress).Should().Equal(orchardSilo);
    }

    [Fact]
    public async Task A_call_with_a_failing_body_is_refused_without_ending_the_pool()
    {
        var pool = await rig.DeployAsync();

        using var response = await rig.RawPostAsync(PoolClusterRoutes.MembershipInsert, pool.Token, "not json");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static SiloAddress NewSilo(int index) => SiloAddress.New(IPAddress.Parse($"10.20.30.{index}"), 11111, index);

    private static MembershipEntry EntryOf(SiloAddress silo, SiloStatus status) => new()
    {
        SiloAddress = silo,
        Status = status,
        HostName = "garage-1",
        SiloName = $"silo-{silo.Generation}",
        RoleName = "pool",
        ProxyPort = 30000,
        StartTime = DateTime.UtcNow,
        IAmAliveTime = DateTime.UtcNow,
        SuspectTimes = [],
    };
}
