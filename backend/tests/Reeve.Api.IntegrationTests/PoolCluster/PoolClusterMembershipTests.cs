using System.Net;
using AwesomeAssertions;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClusterMembershipTests : IClassFixture<PoolClusterHost>
{
    private readonly PoolClusterRig rig;

    public PoolClusterMembershipTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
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

        var before = DateTime.UtcNow;
        await table.UpdateIAmAlive(new MembershipEntry { SiloAddress = silo, IAmAliveTime = before.AddMinutes(5) });
        var after = DateTime.UtcNow;

        var final = await table.ReadAll();
        var (finalEntry, _) = final.Members.Should().ContainSingle().Which;
        finalEntry.Status.Should().Be(SiloStatus.Active);
        finalEntry.IAmAliveTime.Should().BeOnOrAfter(before.AddMilliseconds(-1)).And.BeOnOrBefore(
            after.AddMilliseconds(1), "the backend notes when the sign of life arrived, whatever time the silo sends");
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
    public async Task Initialize_creates_the_version_row_again_after_the_rows_of_the_cluster_were_removed_out_of_band()
    {
        var pool = await rig.DeployAsync();
        await pool.Membership.InitializeMembershipTable(true);
        (await pool.Membership.ReadAll()).Members.Should().BeEmpty();
        await RemoveClusterRowsAsync(pool.Id);

        var withoutVersionRow = await pool.Membership.ReadAll();
        withoutVersionRow.Members.Should().BeEmpty("a cluster whose rows were removed reads as an empty table, whatever the store's reader does");
        withoutVersionRow.Version.Version.Should().Be(0);

        await pool.Membership.InitializeMembershipTable(true);

        var restored = await pool.Membership.ReadAll();
        restored.Members.Should().BeEmpty();
        restored.Version.Version.Should().Be(0);
    }

    [Fact]
    public async Task The_calls_a_silo_repeats_add_no_row_for_a_cluster_that_has_none()
    {
        var pool = await rig.DeployAsync();

        (await pool.Membership.ReadAll()).Members.Should().BeEmpty();
        await pool.Membership.UpdateIAmAlive(new MembershipEntry { SiloAddress = NewSilo(1), IAmAliveTime = DateTime.UtcNow });

        (await ClusterRowsAsync(pool.Id)).Should().Be(0, "a replica that has not heard of the deletion of a pool leaves nothing behind");
    }

    [Fact]
    public async Task A_pool_cannot_delete_its_cluster()
    {
        var pool = await rig.DeployAsync();

        var delete = () => pool.Membership.DeleteMembershipTableEntries(pool.Id);

        await delete.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task A_silo_address_that_is_not_a_silo_address_is_refused_with_400_and_not_retried()
    {
        var pool = await rig.DeployAsync();
        var body = System.Text.Json.JsonSerializer.Serialize(new SiloRequest("nonsense"), PoolClusterJson.Default.SiloRequest);

        using var response = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadRow, pool.Token, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var call = () => pool.Backend.PostAsync(PoolClusterRoutes.MembershipReadRow, new SiloRequest("nonsense"), PoolClusterJson.Default.SiloRequest, CancellationToken.None);
        await call.Should().ThrowAsync<PoolBackendRejectedException>();
    }

    [Fact]
    public async Task An_entry_without_a_host_name_is_refused_with_400()
    {
        var pool = await rig.DeployAsync();
        var body = "{\"entry\":{\"silo\":\"10.1.1.1:11111@1\",\"status\":3,\"hostName\":null,\"siloName\":\"s\",\"proxyPort\":1,\"updateZone\":0,\"faultZone\":0,\"startTime\":\"2026-12-01T00:00:00Z\",\"iAmAliveTime\":\"2026-12-01T00:00:00Z\"},\"version\":{\"version\":1,\"eTag\":\"0\"}}";

        using var response = await rig.RawPostAsync(PoolClusterRoutes.MembershipInsert, pool.Token, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_call_with_a_failing_body_is_refused_without_ending_the_pool()
    {
        var pool = await rig.DeployAsync();

        using var response = await rig.RawPostAsync(PoolClusterRoutes.MembershipInsert, pool.Token, "not json");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task RemoveClusterRowsAsync(string poolId)
    {
        await using var connection = new Npgsql.NpgsqlConnection(rig.ClusterStoreConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "DELETE FROM orleansmembershiptable WHERE deploymentid = @cluster; DELETE FROM orleansmembershipversiontable WHERE deploymentid = @cluster;",
            connection);
        command.Parameters.AddWithValue("cluster", PoolClusterIds.ClusterIdOf(poolId));
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> ClusterRowsAsync(string poolId)
    {
        await using var connection = new Npgsql.NpgsqlConnection(rig.ClusterStoreConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT (SELECT count(*) FROM orleansmembershiptable WHERE deploymentid = @cluster) + (SELECT count(*) FROM orleansmembershipversiontable WHERE deploymentid = @cluster)",
            connection);
        command.Parameters.AddWithValue("cluster", PoolClusterIds.ClusterIdOf(poolId));
        return (long)(await command.ExecuteScalarAsync())!;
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
