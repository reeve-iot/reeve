using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClusterAuthenticationTests : IClassFixture<PoolClusterHost>
{
    private readonly PoolClusterRig rig;

    public PoolClusterAuthenticationTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
    }

    public static TheoryData<string> Routes() => new()
    {
        PoolClusterRoutes.MembershipInitialize,
        PoolClusterRoutes.MembershipCleanup,
        PoolClusterRoutes.MembershipReadRow,
        PoolClusterRoutes.MembershipReadAll,
        PoolClusterRoutes.MembershipInsert,
        PoolClusterRoutes.MembershipUpdate,
        PoolClusterRoutes.MembershipIAmAlive,
        PoolClusterRoutes.StorageRead,
        PoolClusterRoutes.StorageWrite,
        PoolClusterRoutes.StorageClear,
        PoolClusterRoutes.Certificate,
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_missing_malformed_or_unknown_token_is_answered_401_on_every_route(string route)
    {
        using var missing = await rig.RawPostAsync(route, null);
        using var malformed = await rig.RawPostAsync(route, "not-a-pool-token");
        using var unknown = await rig.RawPostAsync(route, PoolTokens.Generate().Raw);

        missing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        malformed.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unknown.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_revoked_token_is_answered_401_on_every_route(string route)
    {
        var pool = await rig.DeployAsync();
        await rig.RotateTokenAsync(pool.Id);

        using var response = await rig.RawPostAsync(route, pool.Token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task The_token_of_a_deleted_pool_is_answered_401_on_every_route(string route)
    {
        var pool = await rig.DeployAsync();
        await rig.DeleteAsync(pool.Id);

        using var response = await rig.RawPostAsync(route, pool.Token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_pool_host_ends_with_the_revoked_token_exit_when_its_token_is_revoked()
    {
        var pool = await rig.DeployAsync();
        await pool.Membership.InitializeMembershipTable(true);
        pool.Exits.Should().BeEmpty();
        await rig.RotateTokenAsync(pool.Id);

        var call = () => pool.Membership.ReadAll();

        await call.Should().ThrowAsync<PoolTokenRevokedException>();
        pool.Exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public async Task Failed_authentications_from_one_source_are_limited_with_429()
    {
        using var limited = rig.WithPermits(2);

        using var first = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);
        using var second = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);
        using var third = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);

        first.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        second.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Admitted_calls_do_not_use_up_the_limit()
    {
        using var limited = rig.WithPermits(2);
        var pool = await rig.DeployAsync();

        for (var call = 0; call < 6; call++)
        {
            using var response = await rig.RawPostAsync(PoolClusterRoutes.MembershipInitialize, pool.Token, "{\"tryInitTableVersion\":true}", limited);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
    }
}
