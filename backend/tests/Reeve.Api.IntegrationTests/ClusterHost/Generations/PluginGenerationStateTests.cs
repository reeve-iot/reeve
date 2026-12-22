using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Api.IntegrationTests.ClusterHost.Generations;

[Collection("IntegrationTests")]
public sealed class PluginGenerationStateTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task An_installed_type_is_in_the_state_at_its_installed_version()
    {
        await factory.ResetDatabaseAsync();
        var typeId = $"state.installed.{Guid.NewGuid():N}";
        await SeedInstallationAsync(typeId, "1.2.0");

        var state = await ReconcileAsync(previous: null);

        state.Types[typeId].InstalledVersion.Should().Be("1.2.0");
        state.Types[typeId].IsInstalled.Should().BeTrue();
    }

    [Fact]
    public async Task An_uninstalled_type_is_in_the_state_as_uninstalled()
    {
        await factory.ResetDatabaseAsync();
        var typeId = $"state.gone.{Guid.NewGuid():N}";
        await SeedUninstallAsync(typeId);

        var state = await ReconcileAsync(previous: null);

        state.Types[typeId].IsInstalled.Should().BeFalse();
        state.Types[typeId].UninstalledUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_reinstalled_type_is_installed_whatever_its_earlier_uninstall_says()
    {
        await factory.ResetDatabaseAsync();
        var typeId = $"state.back.{Guid.NewGuid():N}";
        await SeedUninstallAsync(typeId);
        await SeedInstallationAsync(typeId, "2.0.0");

        var state = await ReconcileAsync(previous: null);

        state.Types[typeId].InstalledVersion.Should().Be("2.0.0");
        state.Types[typeId].UninstalledUtc.Should().BeNull();
    }

    [Fact]
    public async Task An_unchanged_type_keeps_the_object_of_the_previous_state()
    {
        await factory.ResetDatabaseAsync();
        var kept = $"state.kept.{Guid.NewGuid():N}";
        var moved = $"state.moved.{Guid.NewGuid():N}";
        await SeedInstallationAsync(kept, "1.0.0");
        await SeedInstallationAsync(moved, "1.0.0");
        var first = await ReconcileAsync(previous: null);

        await UpdateVersionAsync(moved, "1.1.0");
        var second = await ReconcileAsync(previous: first);

        ReferenceEquals(second.Types[kept], first.Types[kept]).Should().BeTrue(
            "the deferred activation compares the key's state by reference");
        ReferenceEquals(second.Types[moved], first.Types[moved]).Should().BeFalse();
        second.Types[moved].InstalledVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task A_stored_instance_is_in_the_state_with_its_type_enable_flag_and_revision()
    {
        await factory.ResetDatabaseAsync();
        var id = Guid.NewGuid();
        await SeedInstanceAsync(id, "state.instance", enabled: true);

        var state = (PluginInstanceState)await ReconcileAsync(
            new PluginInstanceStateReconciler(Db(), factory.Services), PluginInstanceConvergence.AggregateType, previous: null);

        state.KeyState(id).PluginTypeId.Should().Be("state.instance");
        state.KeyState(id).IsEnabled.Should().BeTrue();
        state.KeyState(id).ConfigRevision.Should().Be(0);
    }

    [Fact]
    public async Task An_instance_with_no_row_reads_as_gone()
    {
        await factory.ResetDatabaseAsync();

        var state = (PluginInstanceState)await ReconcileAsync(
            new PluginInstanceStateReconciler(Db(), factory.Services), PluginInstanceConvergence.AggregateType, previous: null);

        ReferenceEquals(state.KeyState(Guid.NewGuid()), PluginInstanceRowState.Gone).Should().BeTrue();
    }

    [Fact]
    public async Task An_unchanged_instance_keeps_the_object_of_the_previous_state()
    {
        await factory.ResetDatabaseAsync();
        var kept = Guid.NewGuid();
        var moved = Guid.NewGuid();
        await SeedInstanceAsync(kept, "state.kept", enabled: true);
        await SeedInstanceAsync(moved, "state.moved", enabled: true);
        var reconciler = new PluginInstanceStateReconciler(Db(), factory.Services);
        var first = (PluginInstanceState)await ReconcileAsync(reconciler, PluginInstanceConvergence.AggregateType, previous: null);

        await DisableInstanceAsync(moved);
        var second = (PluginInstanceState)await ReconcileAsync(reconciler, PluginInstanceConvergence.AggregateType, previous: first);

        ReferenceEquals(second.KeyState(kept), first.KeyState(kept)).Should().BeTrue(
            "the deferred activation compares the key's state by reference");
        second.KeyState(moved).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_stored_grant_is_in_the_state_under_its_type_id_and_source()
    {
        await factory.ResetDatabaseAsync();
        var repository = Guid.NewGuid();
        await SeedGrantAsync(repository, "state.grant.type", ["devices.read"]);

        var state = (PluginGrantState)await ReconcileAsync(
            new PluginGrantStateReconciler(Db(), factory.Services), PluginGrantConvergence.AggregateType, previous: null);

        state.Types["state.grant.type"].ByRepository[repository].Codes.Should().Equal("devices.read");
    }

    [Fact]
    public async Task A_grant_that_changed_is_the_only_type_whose_state_object_is_replaced()
    {
        await factory.ResetDatabaseAsync();
        var repository = Guid.NewGuid();
        await SeedGrantAsync(repository, "state.grant.kept", ["devices.read"]);
        await SeedGrantAsync(repository, "state.grant.moved", ["devices.read"]);
        var reconciler = new PluginGrantStateReconciler(Db(), factory.Services);
        var first = (PluginGrantState)await ReconcileAsync(reconciler, PluginGrantConvergence.AggregateType, previous: null);

        await ReplaceGrantAsync(repository, "state.grant.moved", ["http.outbound"]);
        var second = (PluginGrantState)await ReconcileAsync(reconciler, PluginGrantConvergence.AggregateType, previous: first);

        ReferenceEquals(second.Types["state.grant.moved"], first.Types["state.grant.moved"]).Should().BeFalse();
        ReferenceEquals(second.Types["state.grant.kept"], first.Types["state.grant.kept"]).Should().BeTrue();
    }

    [Fact]
    public async Task A_stored_pool_assignment_is_in_the_state_under_its_type_id()
    {
        await factory.ResetDatabaseAsync();
        await SeedPoolAssignmentAsync("state.pool.type", "state-pool");

        var state = (PluginPoolAssignmentState)await ReconcileAsync(
            new PluginPoolAssignmentStateReconciler(Db(), factory.Services), PluginPoolAssignmentState.AggregateType, previous: null);

        state.TryPoolOf("state.pool.type").Should().Be("state-pool");
        state.TryPoolOf("state.pool.other").Should().BeNull();
    }

    [Fact]
    public async Task An_assignment_saved_through_the_context_with_its_pool_reaches_the_pool_of_the_type_on_the_running_host()
    {
        await factory.ResetDatabaseAsync();
        var typeId = $"state.reach.{Guid.NewGuid():N}";
        var assignments = factory.Services.GetRequiredService<IPoolAssignments>();
        assignments.PoolOf(typeId).Should().BeNull("a type with no row is unplaced");

        await SeedPoolAssignmentAsync(typeId, "reached-pool");

        await factory.AwaitAppliedAsync();

        assignments.PoolOf(typeId).Should().Be("reached-pool");
        assignments.PoolOf($"state.reach.other.{Guid.NewGuid():N}").Should().BeNull();
    }

    private async Task SeedPoolAssignmentAsync(string typeId, string poolId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.Add(new PluginPool(poolId, "State pool", "hash", DateTimeOffset.UtcNow));
        db.Add(new PluginPoolAssignment(typeId, poolId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private ReconcileDbContextFactory Db() => factory.Services.GetRequiredService<ReconcileDbContextFactory>();

    private async Task SeedInstanceAsync(Guid id, string typeId, bool enabled)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Add(new PluginInstance(id, typeId, "Instance", enabled, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task DisableInstanceAsync(Guid id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstances.SingleAsync(i => i.Id == id)).SetEnabled(false, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    private async Task SeedGrantAsync(Guid repository, string typeId, string[] codes)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginGrants.Add(new PluginGrant(repository, typeId, codes, [], [], DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task ReplaceGrantAsync(Guid repository, string typeId, string[] codes)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginGrants.RemoveRange(db.PluginGrants.Where(g => g.RepositoryId == repository && g.PluginTypeId == typeId));
        db.PluginGrants.Add(new PluginGrant(repository, typeId, codes, [], [], DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task SeedInstallationAsync(string typeId, string version)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), typeId, version, Guid.NewGuid(), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task SeedUninstallAsync(string typeId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginOperations.Add(new PluginOperation(
            PluginOperationKind.Uninstall, typeId, null, "1.0.0", null, Guid.NewGuid(), "replica-a", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task UpdateVersionAsync(string typeId, string version)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installation = await db.PluginInstallations.SingleAsync(i => i.PluginTypeId == typeId);
        installation.SetInstalledVersion(version, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    private async Task<PluginTypeState> ReconcileAsync(PluginTypeState? previous) =>
        (PluginTypeState)await ReconcileAsync(
            new PluginTypeStateReconciler(Db(), factory.Services), PluginTypeCatchUp.AggregateType, previous);

    private async Task<object> ReconcileAsync(IReconciler reconciler, string aggregateType, object? previous)
    {
        var result = await ReconcileResultAsync(reconciler, aggregateType, previous);
        result.Deferred.Should().NotBeNull("the work runs after the swap, not inside the pass");
        return result.State;
    }

    private async Task<ReconcileResult> ReconcileResultAsync(IReconciler reconciler, string aggregateType, object? previous)
    {
        var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync();
        }

        var context = new ReconcileContext(
            aggregateType, 0, 1, 1, previous is null, null, previous, transaction,
            _ => throw new NotSupportedException());

        return await reconciler.ReconcileAsync(context, CancellationToken.None);
    }
}
