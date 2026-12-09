using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class ManagedPoolRowsTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>, IAsyncLifetime
{
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly string TokenA = PoolTokens.Prefix + new string('A', 43);
    private static readonly string TokenB = PoolTokens.Prefix + new string('B', 43);
    private static readonly string TokenC = PoolTokens.Prefix + new string('C', 43);
    private static readonly string TokenD = PoolTokens.Prefix + new string('D', 43);

    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly CollectedLines lines = new();

    public async ValueTask InitializeAsync()
    {
        clock.UtcNow.Returns(Moment);
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.PluginPoolAssignments.ExecuteDeleteAsync();
        await db.PluginPools.ExecuteDeleteAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static PoolConfig Pool(string id, string name, string token, params string[] types) =>
        new(id, name, new DeclaredPoolToken(token), types);

    private static PoolsConfig Declare(params PoolConfig[] pools) => new(pools);

    private Task<IReadOnlyList<(string Type, string? Key)>> ApplyAsync(PoolsConfig config) =>
        world.CapturedAsync(db => new ManagedPoolsApplier(db, clock, lines).ApplyAsync(config));

    private async Task<List<(string Id, string Name, string Hash)>> PoolsAsync()
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return (await db.PluginPools.AsNoTracking().OrderBy(pool => pool.Id).ToListAsync())
            .Select(pool => (pool.Id, pool.Name, pool.TokenHash)).ToList();
    }

    private async Task<List<(string Type, string Pool)>> AssignmentsAsync()
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return (await db.PluginPoolAssignments.AsNoTracking().OrderBy(assignment => assignment.PluginTypeId).ToListAsync())
            .Select(assignment => (assignment.PluginTypeId, assignment.PoolId)).ToList();
    }

    private async Task<Dictionary<string, int>> AuditCountsAsync()
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType.StartsWith("plugin.pool"))
            .GroupBy(entry => entry.EventType)
            .ToDictionaryAsync(group => group.Key, group => group.Count());
    }

    [Fact]
    public async Task An_empty_database_gets_the_declared_pools_with_the_hash_of_each_token_and_the_declared_assignments()
    {
        await ApplyAsync(Declare(
            Pool("garage", "Garage", TokenA, "acme-lock", "acme-camera"),
            Pool("attic", "Attic", TokenB)));

        var pools = await PoolsAsync();
        pools.Select(pool => (pool.Id, pool.Name)).Should().Equal(("attic", "Attic"), ("garage", "Garage"));
        (pools.Single(pool => pool.Id == "garage").Hash == PoolTokens.Hash(TokenA)).Should().BeTrue();
        (pools.Single(pool => pool.Id == "attic").Hash == PoolTokens.Hash(TokenB)).Should().BeTrue();
        (await AssignmentsAsync()).Should().Equal(("acme-camera", "garage"), ("acme-lock", "garage"));
    }

    [Fact]
    public async Task A_pool_that_is_not_declared_is_removed_with_its_assignments()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock"), Pool("attic", "Attic", TokenB, "acme-camera")));

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock")));

        (await PoolsAsync()).Select(pool => pool.Id).Should().Equal("garage");
        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
    }

    [Fact]
    public async Task A_changed_token_replaces_the_hash()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock")));

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenB, "acme-lock")));

        var pool = (await PoolsAsync()).Should().ContainSingle().Subject;
        (pool.Hash == PoolTokens.Hash(TokenB)).Should().BeTrue();
        (pool.Hash == PoolTokens.Hash(TokenA)).Should().BeFalse();
        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
    }

    [Fact]
    public async Task A_changed_name_renames_the_pool()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA)));

        await ApplyAsync(Declare(Pool("garage", "The garage", TokenA)));

        (await PoolsAsync()).Should().ContainSingle().Which.Name.Should().Be("The garage");
    }

    [Fact]
    public async Task A_type_declared_under_another_pool_moves_its_row()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock"), Pool("attic", "Attic", TokenB)));

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA), Pool("attic", "Attic", TokenB, "acme-lock")));

        (await AssignmentsAsync()).Should().Equal(("acme-lock", "attic"));
    }

    [Fact]
    public async Task Applying_the_same_declaration_twice_writes_nothing_and_no_audit_entry()
    {
        var declaration = Declare(Pool("garage", "Garage", TokenA, "acme-lock"));
        await ApplyAsync(declaration);
        var auditBefore = await AuditCountsAsync();
        lines.Clear();

        var entries = await ApplyAsync(declaration);

        entries.Should().BeEmpty("the second application changes no row, so the save writes no change-log entry");
        (await AuditCountsAsync()).Should().Equal(auditBefore);
        lines.Texts.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_change_writes_its_audit_event_and_one_change_log_entry_per_changed_assignment()
    {
        await ApplyAsync(Declare(
            Pool("garage", "Garage", TokenA, "acme-lock", "acme-camera"),
            Pool("old", "Old", TokenC, "acme-sensor")));
        var auditBefore = await AuditCountsAsync();
        lines.Clear();

        var entries = await ApplyAsync(Declare(
            Pool("garage", "Garage two", TokenB, "acme-lock"),
            Pool("shed", "Shed", TokenD, "acme-camera", "acme-meter")));

        var after = await AuditCountsAsync();
        int Added(string eventType) => after.GetValueOrDefault(eventType) - auditBefore.GetValueOrDefault(eventType);
        Added(PluginPoolService.CreatedAuditEvent).Should().Be(1);
        Added(PluginPoolService.TokenRotatedAuditEvent).Should().Be(1);
        Added(ManagedPoolsApplier.RenamedAuditEvent).Should().Be(1);
        Added(PluginPoolService.DeletedAuditEvent).Should().Be(1);
        Added(PluginPoolService.AssignedAuditEvent).Should().Be(3);
        entries.Where(entry => entry.Type == "plugin_pool_assignment").Select(entry => entry.Key)
            .Should().BeEquivalentTo("acme-camera", "acme-sensor", "acme-meter");
        lines.Texts.Should().HaveCount(8);
        await AssertNoTokenInAuditAsync(TokenA, TokenB, TokenC, TokenD);
        lines.Texts.Any(text => new[] { TokenA, TokenB, TokenC, TokenD }.Any(token => text.Contains(token, StringComparison.Ordinal)))
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_declared_row_removed_with_its_type_is_written_again_at_the_next_apply()
    {
        var declaration = Declare(Pool("garage", "Garage", TokenA, "acme-lock"));
        await ApplyAsync(declaration);
        await using (var scope = world.Scope())
        {
            await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPoolAssignments.ExecuteDeleteAsync();
        }

        var entries = await ApplyAsync(declaration);

        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
        entries.Should().Contain(("plugin_pool_assignment", "acme-lock"));
    }

    private async Task AssertNoTokenInAuditAsync(params string[] tokens)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var metadata = await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType.StartsWith("plugin.pool"))
            .Select(entry => entry.MetadataJson ?? string.Empty)
            .ToListAsync();
        foreach (var token in tokens)
        {
            metadata.Any(text => text.Contains(token, StringComparison.Ordinal) || text.Contains(PoolTokens.Hash(token), StringComparison.Ordinal))
                .Should().BeFalse("an audit entry holds neither a token nor its hash");
        }
    }

    private sealed class CollectedLines : ILogger<ManagedPoolsApplier>
    {
        private readonly List<string> texts = [];

        public IReadOnlyList<string> Texts
        {
            get
            {
                lock (texts) return texts.ToList();
            }
        }

        public void Clear()
        {
            lock (texts) texts.Clear();
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information) return;
            lock (texts) texts.Add(formatter(state, exception));
        }
    }
}
