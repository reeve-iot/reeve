using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class ManagedPoolsApplierTests : IDisposable
{
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly string TokenA = PoolTokens.Prefix + new string('A', 43);
    private static readonly string TokenB = PoolTokens.Prefix + new string('B', 43);

    private readonly DbContextOptions<ReeveDbContext> options =
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase($"managed-pools-{Guid.NewGuid():N}").Options;

    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public ManagedPoolsApplierTests() => clock.UtcNow.Returns(Moment);

    public void Dispose()
    {
    }

    private static PoolConfig Pool(string id, string name, string token, params string[] types) =>
        new(id, name, new DeclaredPoolToken(token), types);

    private async Task<int> ApplyAsync(params PoolConfig[] pools)
    {
        await using var db = new ReeveDbContext(options);
        return await new ManagedPoolsApplier(db, clock, NullLogger<ManagedPoolsApplier>.Instance).ApplyAsync(new PoolsConfig(pools));
    }

    private async Task<T> ReadAsync<T>(Func<ReeveDbContext, Task<T>> read)
    {
        await using var db = new ReeveDbContext(options);
        return await read(db);
    }

    [Fact]
    public async Task An_empty_database_gets_the_declared_pools_assignments_and_audit_events_without_an_actor()
    {
        var changes = await ApplyAsync(Pool("garage", "Garage", TokenA, "acme-lock"), Pool("attic", "Attic", TokenB));

        changes.Should().Be(3);
        var pools = await ReadAsync(db => db.PluginPools.AsNoTracking().OrderBy(pool => pool.Id).ToListAsync());
        pools.Select(pool => pool.Id).Should().Equal("attic", "garage");
        (pools.Single(pool => pool.Id == "garage").TokenHash == PoolTokens.Hash(TokenA)).Should().BeTrue();
        pools.All(pool => pool.CreatedAtUtc == Moment).Should().BeTrue();
        (await ReadAsync(db => db.PluginPoolAssignments.AsNoTracking().ToListAsync())).Should().ContainSingle()
            .Which.Should().Match<PluginPoolAssignment>(row => row.PluginTypeId == "acme-lock" && row.PoolId == "garage");
        var audit = await ReadAsync(db => db.AuditEntries.AsNoTracking().ToListAsync());
        audit.Select(entry => entry.EventType).Should().BeEquivalentTo(
            PluginPoolService.CreatedAuditEvent, PluginPoolService.CreatedAuditEvent, PluginPoolService.AssignedAuditEvent);
        audit.All(entry => entry.UserId == null).Should().BeTrue("the declaration has no actor");
        audit.Any(entry => entry.MetadataJson!.Contains(TokenA, StringComparison.Ordinal)
            || entry.MetadataJson.Contains(PoolTokens.Hash(TokenA), StringComparison.Ordinal)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pool_that_is_not_declared_is_removed_with_its_assignments_and_a_move_keeps_one_row()
    {
        await ApplyAsync(Pool("garage", "Garage", TokenA, "acme-lock", "acme-camera"), Pool("attic", "Attic", TokenB, "acme-sensor"));

        await ApplyAsync(Pool("garage", "Garage", TokenA, "acme-lock"));

        (await ReadAsync(db => db.PluginPools.AsNoTracking().Select(pool => pool.Id).ToListAsync())).Should().Equal("garage");
        (await ReadAsync(db => db.PluginPoolAssignments.AsNoTracking().Select(row => row.PluginTypeId).ToListAsync()))
            .Should().Equal("acme-lock");
    }

    [Fact]
    public async Task A_type_declared_under_another_pool_moves_its_row_and_is_audited_as_a_move()
    {
        await ApplyAsync(Pool("garage", "Garage", TokenA, "acme-lock"), Pool("attic", "Attic", TokenB));

        await ApplyAsync(Pool("garage", "Garage", TokenA), Pool("attic", "Attic", TokenB, "acme-lock"));

        (await ReadAsync(db => db.PluginPoolAssignments.AsNoTracking().ToListAsync())).Should().ContainSingle()
            .Which.PoolId.Should().Be("attic");
        var moved = (await ReadAsync(db => db.AuditEntries.AsNoTracking().Where(entry => entry.EventType == PluginPoolService.AssignedAuditEvent).ToListAsync()))
            .Last();
        moved.MetadataJson.Should().Contain("garage").And.Contain("attic");
    }

    [Fact]
    public async Task A_changed_token_replaces_the_hash_and_a_changed_name_renames_the_pool_each_with_its_event()
    {
        await ApplyAsync(Pool("garage", "Garage", TokenA));

        var changes = await ApplyAsync(Pool("garage", "The garage", TokenB));

        changes.Should().Be(2);
        var row = await ReadAsync(db => db.PluginPools.AsNoTracking().SingleAsync());
        row.Name.Should().Be("The garage");
        (row.TokenHash == PoolTokens.Hash(TokenB)).Should().BeTrue();
        (await ReadAsync(db => db.AuditEntries.AsNoTracking().Select(entry => entry.EventType).ToListAsync())).Should().Contain(
            [PluginPoolService.TokenRotatedAuditEvent, ManagedPoolsApplier.RenamedAuditEvent]);
    }

    [Fact]
    public async Task Applying_the_same_declaration_twice_changes_nothing_and_adds_no_audit_entry()
    {
        await ApplyAsync(Pool("garage", "Garage", TokenA, "acme-lock"));
        var auditBefore = await ReadAsync(db => db.AuditEntries.CountAsync());

        var changes = await ApplyAsync(Pool("garage", "Garage", TokenA, "acme-lock"));

        changes.Should().Be(0);
        (await ReadAsync(db => db.AuditEntries.CountAsync())).Should().Be(auditBefore);
    }

    [Fact]
    public async Task The_boot_entry_applies_a_managed_declaration_and_leaves_a_host_that_is_not_managed_alone()
    {
        var managed = Substitute.For<IFeatureConfig<PoolsConfig>>();
        managed.IsManaged.Returns(true);
        managed.TryGet().Returns(new PoolsConfig([Pool("garage", "Garage", TokenA, "acme-lock")]));
        var unmanaged = Substitute.For<IFeatureConfig<PoolsConfig>>();
        unmanaged.IsManaged.Returns(false);

        await ManagedPoolsApplier.ApplyAtBootAsync(Services(unmanaged, safeMode: false));
        (await ReadAsync(db => db.PluginPools.CountAsync())).Should().Be(0);

        await ManagedPoolsApplier.ApplyAtBootAsync(Services(managed, safeMode: false));
        (await ReadAsync(db => db.PluginPools.CountAsync())).Should().Be(1);
    }

    [Fact]
    public async Task The_boot_entry_in_safe_mode_validates_and_writes_nothing()
    {
        var managed = Substitute.For<IFeatureConfig<PoolsConfig>>();
        managed.IsManaged.Returns(true);
        managed.TryGet().Returns(new PoolsConfig([Pool("garage", "Garage", TokenA, "acme-lock")]));

        await ManagedPoolsApplier.ApplyAtBootAsync(Services(managed, safeMode: true));

        (await ReadAsync(db => db.PluginPools.CountAsync())).Should().Be(0);
        (await ReadAsync(db => db.PluginPoolAssignments.CountAsync())).Should().Be(0);
        (await ReadAsync(db => db.AuditEntries.CountAsync())).Should().Be(0);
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
