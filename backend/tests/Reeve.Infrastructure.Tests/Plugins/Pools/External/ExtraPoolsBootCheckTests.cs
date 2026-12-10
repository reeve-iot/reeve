using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class ExtraPoolsBootCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static Task EnforceAsync(bool clustered, params string[] poolIds) => EnforceAsync(clustered, null, poolIds);

    private static Task EnforceAsync(bool clustered, PoolEgressProxyOptions? egressProxy, params string[] poolIds) =>
        EnforceAsync(clustered, new PluginPoolsOptions { EgressProxy = egressProxy }, poolIds.Select(id => new PluginPool(id, id, "hash", Now)).ToArray());

    private static async Task EnforceAsync(bool clustered, PluginPoolsOptions poolsOptions, params PluginPool[] pools)
    {
        var databaseName = $"extra-pools-boot-{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options;
        await using (var seed = new ReeveDbContext(options))
        {
            seed.PluginPools.AddRange(pools);

            await seed.SaveChangesAsync();
        }

        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        var services = new ServiceCollection();
        services.AddSingleton(coordination);
        var optionsInstance = Options.Create(poolsOptions);
        services.AddSingleton(optionsInstance);
        services.AddSingleton(new PoolLaunches(optionsInstance));
        services.AddScoped(_ => new ReeveDbContext(options));
        await using var provider = services.BuildServiceProvider();

        await ExtraPoolsBootCheck.EnforceAsync(provider);
    }

    [Fact]
    public async Task A_clustered_host_with_extra_pools_fails_with_the_text_that_names_their_ids_in_order()
    {
        var act = () => EnforceAsync(clustered: true, "zeta", "alpha");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(
            "This host is clustered and has extra plugin pools (alpha, zeta). A clustered host runs the default pool only: "
            + "delete the pools on a host that is not clustered, or unset Coordination:Clustered.");
    }

    [Fact]
    public async Task A_clustered_host_without_extra_pools_passes()
    {
        var act = () => EnforceAsync(clustered: true);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_host_that_is_not_clustered_passes_with_extra_pools()
    {
        var act = () => EnforceAsync(clustered: false, "alpha");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_clustered_host_with_the_egress_proxy_section_is_refused_at_boot()
    {
        var section = new PoolEgressProxyOptions { ListenAddress = "0.0.0.0", Port = 9000, AdvertisedHost = "backend" };

        var act = () => EnforceAsync(clustered: true, section);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("Plugins:Pools:EgressProxy").And.Contain("clustered host runs no pools that connect from outside");
    }

    [Fact]
    public async Task A_clustered_host_with_an_empty_egress_proxy_section_passes()
    {
        var act = () => EnforceAsync(clustered: true, new PoolEgressProxyOptions());

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_host_that_is_not_clustered_passes_with_the_egress_proxy_section()
    {
        var section = new PoolEgressProxyOptions { ListenAddress = "0.0.0.0", Port = 9000, AdvertisedHost = "backend" };

        var act = () => EnforceAsync(clustered: false, section);

        await act.Should().NotThrowAsync();
    }

    private static string TokenOf(char fill) => PoolTokens.Prefix + new string(fill, 43);

    private static PluginPoolsOptions NoLaunch(string? token = null) =>
        new() { Default = { Launch = DefaultPoolLaunch.None, Token = token ?? TokenOf('d') } };

    [Fact]
    public async Task A_clustered_host_that_launches_no_default_pool_is_refused_at_boot()
    {
        var act = () => EnforceAsync(clustered: true, NoLaunch());

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(
            "This host is clustered and Plugins:Pools:Default:Launch is None. A clustered host launches its own default pool on every replica: "
            + "set Plugins:Pools:Default:Launch to Child, or unset Coordination:Clustered.");
    }

    [Fact]
    public async Task A_host_that_is_not_clustered_passes_with_no_launch()
    {
        var act = () => EnforceAsync(clustered: false, NoLaunch());

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_default_token_that_is_the_token_of_a_pool_is_refused_naming_the_pool_and_never_the_token()
    {
        var shared = TokenOf('s');
        var act = () => EnforceAsync(
            clustered: false,
            NoLaunch(shared),
            new PluginPool("alpha", "alpha", PoolTokens.Hash(TokenOf('a')), Now),
            new PluginPool("garage", "garage", PoolTokens.Hash(shared), Now));

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;

        message.Should().Contain("'garage'").And.NotContain("'alpha'")
            .And.Contain("Plugins:Pools:Default:Token").And.Contain("give the default pool a token of its own").And.NotContain("rotate")
            .And.NotContain(shared).And.NotContain(PoolTokens.Hash(shared));
    }

    [Fact]
    public async Task A_default_token_of_its_own_passes_beside_pools_with_rows()
    {
        var act = () => EnforceAsync(
            clustered: false,
            NoLaunch(TokenOf('s')),
            new PluginPool("garage", "garage", PoolTokens.Hash(TokenOf('g')), Now));

        await act.Should().NotThrowAsync();
    }
}
