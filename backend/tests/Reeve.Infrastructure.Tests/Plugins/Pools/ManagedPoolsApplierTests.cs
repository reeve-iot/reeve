using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class ManagedPoolsApplierTests
{
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly string TokenA = PoolTokens.Prefix + new string('A', 43);

    private readonly DbContextOptions<ReeveDbContext> options =
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unreachable.invalid;Database=never;Username=never;Password=never;Timeout=1").Options;

    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public ManagedPoolsApplierTests() => clock.UtcNow.Returns(Moment);

    private static PoolConfig Pool(string id, string name, string token, params string[] types) =>
        new(id, name, new DeclaredPoolToken(token), types);

    [Fact]
    public async Task The_boot_entry_leaves_a_host_that_is_not_managed_alone()
    {
        var unmanaged = Substitute.For<IFeatureConfig<PoolsConfig>>();
        unmanaged.IsManaged.Returns(false);

        var act = () => ManagedPoolsApplier.ApplyAtBootAsync(Services(unmanaged, safeMode: false));

        await act.Should().NotThrowAsync("a host that is not managed reads and writes no table");
    }

    [Fact]
    public async Task The_boot_entry_in_safe_mode_validates_and_writes_nothing()
    {
        var managed = Substitute.For<IFeatureConfig<PoolsConfig>>();
        managed.IsManaged.Returns(true);
        managed.TryGet().Returns(new PoolsConfig([Pool("garage", "Garage", TokenA, "acme-lock")]));

        var act = () => ManagedPoolsApplier.ApplyAtBootAsync(Services(managed, safeMode: true));

        await act.Should().NotThrowAsync("safe mode reads and writes no table");
    }

    private ServiceProvider Services(IFeatureConfig<PoolsConfig> feature, bool safeMode)
    {
        var safe = Substitute.For<ISafeModeState>();
        safe.IsActive.Returns(safeMode);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(feature);
        services.AddSingleton(safe);
        services.AddSingleton(clock);
        services.AddScoped(_ => new ReeveDbContext(options));
        services.AddScoped<ManagedPoolsApplier>();
        return services.BuildServiceProvider();
    }
}
