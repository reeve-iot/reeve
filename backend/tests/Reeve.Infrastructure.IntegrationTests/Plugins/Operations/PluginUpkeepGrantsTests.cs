using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Operations;

[Collection("InfrastructureIntegration")]
public sealed class PluginUpkeepGrantsTests
{
    private const string FromVersion = "1.0.0";
    private const string ToVersion = "2.0.0";
    private static readonly DateTimeOffset StagedAt = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IClusterBus bus = Substitute.For<IClusterBus>();
    private readonly IWorkloadConsentEnforcer consent = Substitute.For<IWorkloadConsentEnforcer>();

    private static async Task<PluginGrant> SeedStagedAsync(ReeveDbContext db, string pluginTypeId)
    {
        var grant = new PluginGrant(Guid.NewGuid(), pluginTypeId, ["http.outbound"], [], ["*"], StagedAt.AddDays(-1),
            installedVersion: FromVersion);
        grant.SetGrantsForUpdate(["http.outbound"], [], ["config:Field:host"], ToVersion, StagedAt);
        db.PluginGrants.Add(grant);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return grant;
    }

    private Task<StagedUpdateGrantSettled> SettleAsync(ReeveDbContext db, Guid grantId) =>
        new PluginUpkeepGrants(
                db, updates, new GrantDeploymentConsentStore(db), consent, audit, bus, new FakeTimeProvider(StagedAt.AddMinutes(5)),
                NullLogger<PluginUpkeepGrants>.Instance)
            .SettleAsync(grantId, StagedUpdateGrant.UnobservedRolloutLimit, CancellationToken.None);

    [Fact]
    public async Task A_rolled_back_update_gets_the_grant_in_force_before_it_and_announces_the_change()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var pluginTypeId = $"acme.restore{Guid.NewGuid():N}";
        var grant = await SeedStagedAsync(db, pluginTypeId);
        updates.RolloutOutcomeAsync(pluginTypeId, ToVersion, StagedAt, Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(PluginUpdateOutcomeState.RolledBack, FromVersion, ToVersion, null));

        await SettleAsync(db, grant.Id);

        db.ChangeTracker.Clear();
        var stored = await db.PluginGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id);
        stored.GrantedHosts().Should().Equal(["*"]);
        stored.UpdateRestorePointJson.Should().BeNull();
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == StagedUpdateGrant.RestoredAuditAction), Arg.Any<CancellationToken>());
        await bus.ReceivedWithAnyArgs(1).PublishAsync(default!, default(Reeve.Workloads.Abstractions.WorkloadReconcileRequestMessage)!, default);
    }

    [Fact]
    public async Task An_owner_edit_that_holds_the_row_while_the_settle_starts_is_kept()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var pluginTypeId = $"acme.restore{Guid.NewGuid():N}";
        var grant = await SeedStagedAsync(db, pluginTypeId);
        updates.RolloutOutcomeAsync(pluginTypeId, ToVersion, StagedAt, Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(PluginUpdateOutcomeState.RolledBack, FromVersion, ToVersion, null));
        await using var ownerConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await ownerConnection.OpenAsync();
        await using var ownerTransaction = await ownerConnection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
            "SELECT 1 FROM integration.plugin_grants WHERE \"Id\" = @id FOR UPDATE", ownerConnection, ownerTransaction))
        {
            hold.Parameters.AddWithValue("id", grant.Id);
            await hold.ExecuteScalarAsync();
        }

        var settle = SettleAsync(db, grant.Id);
        await using (var observer = new NpgsqlConnection(db.Database.GetConnectionString()))
        {
            await observer.OpenAsync();
            await UntilAnotherBackendWaitsOnALockAsync(observer);
        }
        await using (var edit = new NpgsqlCommand(
            "UPDATE integration.plugin_grants SET granted_hosts_csv = 'api.example.com', update_restore_point_json = NULL WHERE \"Id\" = @id",
            ownerConnection, ownerTransaction))
        {
            edit.Parameters.AddWithValue("id", grant.Id);
            await edit.ExecuteNonQueryAsync();
        }
        await ownerTransaction.CommitAsync();
        var settled = await settle.WaitAsync(TimeSpan.FromSeconds(30));

        settled.Settlement.Should().Be(StagedUpdateGrantSettlement.Dropped);
        db.ChangeTracker.Clear();
        (await db.PluginGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id)).GrantedHosts().Should().Equal(["api.example.com"]);
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    private static async Task UntilAnotherBackendWaitsOnALockAsync(NpgsqlConnection observer)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var probe = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND pid <> pg_backend_pid()",
            observer);
        while ((long)(await probe.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
    }
}
