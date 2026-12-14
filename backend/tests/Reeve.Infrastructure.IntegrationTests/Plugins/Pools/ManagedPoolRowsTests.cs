using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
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
        await world.CapturedAsync(async db =>
        {
            db.PluginPoolAssignments.RemoveRange(await db.PluginPoolAssignments.ToListAsync());
            db.PluginPools.RemoveRange(await db.PluginPools.ToListAsync());
            await db.SaveChangesAsync();
        });
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static PoolConfig Pool(string id, string name, string token, params string[] types) =>
        new(id, name, new DeclaredPoolToken(token), types);

    private static readonly IReadOnlySet<string> LoadedTypes = new HashSet<string>(StringComparer.Ordinal);

    private static PoolsConfig Declare(params PoolConfig[] pools) => new(pools);

    private Task<IReadOnlyList<(string Type, string? Key)>> ApplyAsync(PoolsConfig config, IReadOnlySet<string>? loaded = null) =>
        world.CapturedAsync(db => new ManagedPoolsApplier(db, clock, lines).ApplyAsync(config, loaded ?? LoadedTypes));

    private async Task<List<string>> DefaultsAsync()
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginPools.AsNoTracking().Where(pool => pool.IsDefault).Select(pool => pool.Id).ToListAsync();
    }

    private async Task<List<(string Id, string Name)>> PoolsAsync()
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return (await db.PluginPools.AsNoTracking().OrderBy(pool => pool.Id).ToListAsync())
            .Select(pool => (pool.Id, pool.Name)).ToList();
    }

    private async Task<bool> HashEqualsAsync(string poolId, string token)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var hash = await db.PluginPools.AsNoTracking().Where(pool => pool.Id == poolId).Select(pool => pool.TokenHash).SingleAsync();
        return hash == PoolTokens.Hash(token);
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

    private async Task<HashSet<Guid>> AuditIdsAsync()
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return (await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType.StartsWith("plugin.pool"))
            .Select(entry => entry.Id)
            .ToListAsync()).ToHashSet();
    }

    private async Task<List<string>> AuditMetadataAddedAfterAsync(HashSet<Guid> before, string eventType)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType == eventType)
            .Select(entry => new { entry.Id, entry.MetadataJson })
            .ToListAsync();
        return rows.Where(row => !before.Contains(row.Id)).Select(row => row.MetadataJson ?? string.Empty).ToList();
    }

    [Fact]
    public async Task An_empty_database_gets_the_declared_pools_with_the_hash_of_each_token_and_the_declared_assignments()
    {
        var auditBefore = await AuditCountsAsync();

        await ApplyAsync(Declare(
            Pool("garage", "Garage", TokenA, "acme-lock", "acme-camera"),
            Pool("attic", "Attic", TokenB)));

        var pools = await PoolsAsync();
        pools.Should().Equal(("attic", "Attic"), ("garage", "Garage"));
        (await HashEqualsAsync("garage", TokenA)).Should().BeTrue("the pool garage holds the hash of its declared token");
        (await HashEqualsAsync("attic", TokenB)).Should().BeTrue("the pool attic holds the hash of its declared token");
        (await AssignmentsAsync()).Should().Equal(("acme-camera", "garage"), ("acme-lock", "garage"));
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginPools.AsNoTracking().AllAsync(pool => pool.CreatedAtUtc == Moment)).Should().BeTrue("a declared pool carries the moment of the apply");
        var after = await AuditCountsAsync();
        int Added(string eventType) => after.GetValueOrDefault(eventType) - auditBefore.GetValueOrDefault(eventType);
        Added(PluginPoolService.CreatedAuditEvent).Should().Be(2);
        Added(PluginPoolService.AssignedAuditEvent).Should().Be(2);
        (after.Values.Sum() - auditBefore.Values.Sum()).Should().Be(4, "no other plugin.pool audit event was written");
        (await db.AuditEntries.AsNoTracking().AnyAsync(entry => entry.EventType.StartsWith("plugin.pool") && entry.UserId != null))
            .Should().BeFalse("the declaration has no actor");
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
    public async Task An_undeclared_pool_holding_an_installed_type_refuses_the_start_and_writes_nothing()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock"), Pool("attic", "Attic", TokenB)));
        var loaded = new HashSet<string>(StringComparer.Ordinal) { "acme-lock" };
        var auditBefore = await AuditCountsAsync();

        var refused = await FluentActions.Awaiting(() => ApplyAsync(Declare(Pool("attic", "Attic", TokenB)), loaded))
            .Should().ThrowAsync<ManagedPoolsRefusedException>();

        refused.Which.Message.Should().Be(
            "Managed:Pools no longer declares the pool 'garage', which holds the plugin types acme-lock. Declare the pool again, or list those types under a declared pool, and start again.");
        (await PoolsAsync()).Select(pool => pool.Id).Should().Equal("attic", "garage");
        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
        (await AuditCountsAsync()).Should().Equal(auditBefore);
    }

    [Fact]
    public async Task An_undeclared_pool_whose_type_the_declaration_moves_is_removed_without_a_refusal()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock")));
        var loaded = new HashSet<string>(StringComparer.Ordinal) { "acme-lock" };

        await ApplyAsync(Declare(Pool("shed", "Shed", TokenB, "acme-lock")), loaded);

        (await PoolsAsync()).Select(pool => pool.Id).Should().Equal("shed");
        (await AssignmentsAsync()).Should().Equal(("acme-lock", "shed"));
    }

    [Fact]
    public async Task The_declared_default_is_applied_and_audited_without_an_actor()
    {
        var before = await AuditIdsAsync();

        var entries = await ApplyAsync(Declare(Pool("garage", "Garage", TokenA), Pool("attic", "Attic", TokenB) with { IsDefault = true }));

        (await DefaultsAsync()).Should().Equal("attic");
        var added = await AuditMetadataAddedAfterAsync(before, PluginPoolService.DefaultSetAuditEvent);
        added.Should().ContainSingle().Which.Should().Contain("attic");
    }

    [Fact]
    public async Task A_default_that_is_no_longer_declared_is_cleared_and_a_moved_default_leaves_one_default()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA) with { IsDefault = true }, Pool("attic", "Attic", TokenB)));

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA), Pool("attic", "Attic", TokenB) with { IsDefault = true }));
        (await DefaultsAsync()).Should().Equal("attic");

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA), Pool("attic", "Attic", TokenB)));
        (await DefaultsAsync()).Should().BeEmpty("a declaration without a default leaves no default");
    }

    [Fact]
    public async Task A_type_that_is_no_longer_listed_keeps_its_placement()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock")));

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA)));

        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
    }

    [Fact]
    public async Task A_changed_token_replaces_the_hash()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock")));

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenB, "acme-lock")));

        (await PoolsAsync()).Should().ContainSingle();
        (await HashEqualsAsync("garage", TokenB)).Should().BeTrue("the pool garage holds the hash of the new token");
        (await HashEqualsAsync("garage", TokenA)).Should().BeFalse("the pool garage no longer holds the hash of the old token");
        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
    }

    [Fact]
    public async Task A_replaced_token_captures_the_pool_row()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock")));

        var entries = await ApplyAsync(Declare(Pool("garage", "Garage", TokenB, "acme-lock")));

        entries.Should().Equal([("plugin_pool", "garage")], "the replaced hash reaches every replica as an entry of the pool");
    }

    [Fact]
    public async Task An_apply_that_waited_for_the_lock_reads_the_rows_the_holder_wrote_and_changes_nothing()
    {
        var declaration = Declare(Pool("garage", "Garage", TokenA, "acme-lock"));
        await using var holder = await AdvisoryLockHolder.HoldAsync(world.ConnectionString, "managed-pools-apply");
        await WriteDeclaredRowsAsync(holder);

        var running = Task.Run(() => ApplyAsync(declaration));
        await AdvisoryLockHolder.WaitForWaiterAsync(world.ConnectionString, running);
        running.IsCompleted.Should().BeFalse("the apply waits while another connection holds the lock");
        await holder.Transaction.CommitAsync();
        var entries = await running.WaitAsync(TimeSpan.FromSeconds(30));

        entries.Should().BeEmpty("the apply read the rows after the holder committed them, so it has nothing to write");
        (await PoolsAsync()).Should().Equal(("garage", "Garage"));
        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
    }

    [Fact]
    public async Task A_changed_name_renames_the_pool()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA)));

        await ApplyAsync(Declare(Pool("garage", "The garage", TokenA)));

        (await PoolsAsync()).Should().ContainSingle().Which.Name.Should().Be("The garage");
    }

    private async Task<int> RequiredProcessesAsync(string poolId)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginPools.AsNoTracking().Where(pool => pool.Id == poolId).Select(pool => pool.RequiredProcesses).SingleAsync();
    }

    [Fact]
    public async Task A_declared_required_count_that_changes_is_stored_with_one_audit_entry_and_one_log_line()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA)));
        var before = await AuditIdsAsync();
        lines.Clear();

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA) with { RequiredProcesses = 0 }));

        (await RequiredProcessesAsync("garage")).Should().Be(0);
        var added = await AuditMetadataAddedAfterAsync(before, PluginPoolService.RequiredProcessesChangedAuditEvent);
        using var metadata = System.Text.Json.JsonDocument.Parse(added.Should().ContainSingle().Subject);
        metadata.RootElement.GetProperty("poolId").GetString().Should().Be("garage");
        metadata.RootElement.GetProperty("fromRequiredProcesses").GetInt32().Should().Be(1);
        metadata.RootElement.GetProperty("toRequiredProcesses").GetInt32().Should().Be(0);
        lines.Texts.Count.Should().Be(1, "one Information line for the changed count");
    }

    [Fact]
    public async Task Applying_an_equal_required_count_writes_nothing_and_no_audit_entry()
    {
        var declaration = Declare(Pool("garage", "Garage", TokenA) with { RequiredProcesses = 0 });
        await ApplyAsync(declaration);
        var auditBefore = await AuditCountsAsync();
        lines.Clear();

        var entries = await ApplyAsync(declaration);

        entries.Should().BeEmpty();
        (await AuditCountsAsync()).Should().Equal(auditBefore);
        lines.Texts.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_type_declared_under_another_pool_moves_its_row()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock"), Pool("attic", "Attic", TokenB)));
        var auditBefore = await AuditIdsAsync();

        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA), Pool("attic", "Attic", TokenB, "acme-lock")));

        (await AssignmentsAsync()).Should().Equal(("acme-lock", "attic"));
        var assigned = await AuditMetadataAddedAfterAsync(auditBefore, PluginPoolService.AssignedAuditEvent);
        assigned.Any(text => text.Contains("garage", StringComparison.Ordinal) && text.Contains("attic", StringComparison.Ordinal))
            .Should().BeTrue("the move is audited from the old pool to the new one");
    }

    [Fact]
    public async Task One_save_moves_a_type_from_a_pool_it_removes_into_a_pool_it_creates()
    {
        await ApplyAsync(Declare(Pool("garage", "Garage", TokenA, "acme-lock")));

        await ApplyAsync(Declare(Pool("shed", "Shed", TokenB, "acme-lock")));

        (await PoolsAsync()).Should().Equal(("shed", "Shed"));
        (await AssignmentsAsync()).Should().Equal(("acme-lock", "shed"));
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
        lines.Texts.Count.Should().Be(0, "a declaration that matches the tables logs nothing");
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
        await AssertNoTokenInAuditAsync(TokenA, TokenB, TokenC, TokenD);
        lines.Texts.Any(text => new[] { TokenA, TokenB, TokenC, TokenD }.Any(token => text.Contains(token, StringComparison.Ordinal)))
            .Should().BeFalse();
        lines.Texts.Count.Should().Be(7, "one Information line for each row the apply changed");
    }

    [Fact]
    public async Task A_declared_row_removed_with_its_type_is_written_again_at_the_next_apply()
    {
        var declaration = Declare(Pool("garage", "Garage", TokenA, "acme-lock"));
        await ApplyAsync(declaration);
        await world.CapturedAsync(async db =>
        {
            db.PluginPoolAssignments.RemoveRange(await db.PluginPoolAssignments.ToListAsync());
            await db.SaveChangesAsync();
        });

        var entries = await ApplyAsync(declaration);

        (await AssignmentsAsync()).Should().Equal(("acme-lock", "garage"));
        entries.Should().Contain(("plugin_pool_assignment", "acme-lock"));
    }

    private static async Task WriteDeclaredRowsAsync(AdvisoryLockHolder holder)
    {
        await using var pool = new NpgsqlCommand(
            "INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc) VALUES ('garage', 'Garage', @hash, @at)",
            holder.Connection, holder.Transaction);
        pool.Parameters.AddWithValue("hash", PoolTokens.Hash(TokenA));
        pool.Parameters.AddWithValue("at", Moment);
        await pool.ExecuteNonQueryAsync();
        await using var assignment = new NpgsqlCommand(
            "INSERT INTO integration.plugin_pool_assignments (plugin_type_id, pool_id, assigned_at_utc) VALUES ('acme-lock', 'garage', @at)",
            holder.Connection, holder.Transaction);
        assignment.Parameters.AddWithValue("at", Moment);
        await assignment.ExecuteNonQueryAsync();
    }

    private async Task AssertNoTokenInAuditAsync(params string[] tokens)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var metadata = (await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType.StartsWith("plugin.pool"))
            .Select(entry => entry.MetadataJson)
            .ToListAsync()).Select(text => text ?? string.Empty).ToList();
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
