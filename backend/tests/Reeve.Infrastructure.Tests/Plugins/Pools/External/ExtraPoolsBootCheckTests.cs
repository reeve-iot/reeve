using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class ExtraPoolsBootCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static async Task EnforceAsync(PluginPoolsOptions poolsOptions, params PluginPool[] pools)
    {
        var databaseName = $"extra-pools-boot-{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options;
        await using (var seed = new ReeveDbContext(options))
        {
            seed.PluginPools.AddRange(pools);

            await seed.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        var optionsInstance = Options.Create(poolsOptions);
        services.AddSingleton(optionsInstance);
        services.AddSingleton(new PoolLaunches(optionsInstance));
        services.AddScoped(_ => new ReeveDbContext(options));
        await using var provider = services.BuildServiceProvider();

        await ExtraPoolsBootCheck.EnforceAsync(provider);
    }

    private static string TokenOf(char fill) => PoolTokens.Prefix + new string(fill, 43);

    private static PluginPoolsOptions NoLaunch(string? token = null) =>
        new() { Default = { Launch = DefaultPoolLaunch.None, Token = token ?? TokenOf('d') } };

    [Fact]
    public async Task A_host_with_the_egress_proxy_section_passes()
    {
        var section = new PoolEgressProxyOptions { ListenAddress = "0.0.0.0", Port = 9000, AdvertisedHost = "backend" };
        var poolsOptions = NoLaunch();
        poolsOptions.EgressProxy = section;

        var act = () => EnforceAsync(poolsOptions);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_host_that_launches_no_default_pool_passes_with_no_pool_row()
    {
        var act = () => EnforceAsync(NoLaunch());

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_default_token_that_is_the_token_of_a_pool_is_refused_naming_the_pool_and_never_the_token()
    {
        var shared = TokenOf('s');
        var act = () => EnforceAsync(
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
            NoLaunch(TokenOf('s')),
            new PluginPool("garage", "garage", PoolTokens.Hash(TokenOf('g')), Now));

        await act.Should().NotThrowAsync();
    }
}
