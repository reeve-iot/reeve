using System.Net;
using AwesomeAssertions;
using Orleans.Runtime;
using Orleans.Storage;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClusterStorageTests : IClassFixture<PoolClusterHost>
{
    private const string GrainType = "pool-instance";

    private readonly PoolClusterRig rig;

    public PoolClusterStorageTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
    }

    [Fact]
    public async Task A_grain_state_writes_reads_conflicts_on_a_stale_etag_and_clears()
    {
        var pool = await rig.DeployAsync();
        var storage = pool.Storage;
        var grain = GrainId.Create(GrainType, "lamp");
        var first = new TestGrainState { State = new SampleState { Text = "one" } };

        await storage.WriteStateAsync(GrainType, grain, first);
        var firstEtag = first.ETag;

        var read = new TestGrainState();
        await storage.ReadStateAsync(GrainType, grain, read);
        read.RecordExists.Should().BeTrue();
        read.State.Text.Should().Be("one");
        read.ETag.Should().Be(firstEtag);

        read.State.Text = "two";
        await storage.WriteStateAsync(GrainType, grain, read);
        read.ETag.Should().NotBe(firstEtag);

        var stale = new TestGrainState { State = new SampleState { Text = "stale" }, ETag = firstEtag };
        var conflict = () => storage.WriteStateAsync(GrainType, grain, stale);
        await conflict.Should().ThrowAsync<InconsistentStateException>();

        var current = new TestGrainState();
        await storage.ReadStateAsync(GrainType, grain, current);
        current.State.Text.Should().Be("two");

        await storage.ClearStateAsync(GrainType, grain, current);
        var cleared = new TestGrainState();
        await storage.ReadStateAsync(GrainType, grain, cleared);
        cleared.RecordExists.Should().BeFalse();
        cleared.State.Text.Should().BeEmpty();

        current.State = new SampleState { Text = "three" };
        await storage.WriteStateAsync(GrainType, grain, current);
        int.Parse(current.ETag!).Should().BeGreaterThan(int.Parse(firstEtag!), "a clear keeps the version rising");
    }

    [Fact]
    public async Task An_etag_that_is_not_a_version_number_is_refused_with_400()
    {
        var pool = await rig.DeployAsync();
        var body = System.Text.Json.JsonSerializer.Serialize(
            new GrainStateWriteRequest(GrainType, GrainId.Create(GrainType, "x").ToString(), "{\"text\":\"x\"}"u8.ToArray(), "abc"),
            PoolClusterJson.Default.GrainStateWriteRequest);

        using var response = await rig.RawPostAsync(PoolClusterRoutes.StorageWrite, pool.Token, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_pool_cannot_read_write_or_clear_the_state_of_another_pool()
    {
        var garage = await rig.DeployAsync();
        var orchard = await rig.DeployAsync();
        var grain = GrainId.Create(GrainType, "shared-name");
        var garageState = new TestGrainState { State = new SampleState { Text = "garage secret" } };
        await garage.Storage.WriteStateAsync(GrainType, grain, garageState);

        var seen = new TestGrainState();
        await orchard.Storage.ReadStateAsync(GrainType, grain, seen);
        seen.RecordExists.Should().BeFalse("the same grain type and id in another pool is another record");
        seen.State.Text.Should().BeEmpty();

        var orchardState = new TestGrainState { State = new SampleState { Text = "orchard" } };
        await orchard.Storage.WriteStateAsync(GrainType, grain, orchardState);
        await orchard.Storage.ClearStateAsync(GrainType, grain, orchardState);

        var garageAfter = new TestGrainState();
        await garage.Storage.ReadStateAsync(GrainType, grain, garageAfter);
        garageAfter.State.Text.Should().Be("garage secret");
        garageAfter.ETag.Should().Be(garageState.ETag);
    }

    [Fact]
    public async Task A_service_id_in_the_request_is_ignored_and_the_state_lands_with_the_pool_of_the_token()
    {
        var garage = await rig.DeployAsync();
        var orchard = await rig.DeployAsync();
        var grain = GrainId.Create(GrainType, "forged");
        var forged = System.Text.Json.JsonSerializer.Serialize(
            new { grainType = GrainType, grainId = grain.ToString(), state = Convert.ToBase64String("{\"text\":\"x\"}"u8.ToArray()), eTag = (string?)null, serviceId = orchard.Id, clusterId = orchard.Id },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        using var response = await rig.RawPostAsync(PoolClusterRoutes.StorageWrite, garage.Token, forged);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var inGarage = new TestGrainState();
        var inOrchard = new TestGrainState();
        await garage.Storage.ReadStateAsync(GrainType, grain, inGarage);
        await orchard.Storage.ReadStateAsync(GrainType, grain, inOrchard);
        inGarage.RecordExists.Should().BeTrue();
        inOrchard.RecordExists.Should().BeFalse();
    }

    [Fact]
    public async Task A_grain_id_that_is_not_a_grain_id_is_refused_with_400()
    {
        var pool = await rig.DeployAsync();
        var body = System.Text.Json.JsonSerializer.Serialize(new GrainStateKey(GrainType, "not-a-grain-id"), PoolClusterJson.Default.GrainStateKey);

        using var response = await rig.RawPostAsync(PoolClusterRoutes.StorageRead, pool.Token, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private sealed class TestGrainState : Orleans.IGrainState<SampleState>
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public SampleState State { get; set; } = new();

        public string? ETag { get; set; }

        public bool RecordExists { get; set; }
    }
}
