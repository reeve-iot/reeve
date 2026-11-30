using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginGrantRestoreJobTests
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

    private ServiceProvider Provider(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(updates);
        services.AddSingleton(audit);
        services.AddSingleton(bus);
        services.AddSingleton(consent);
        services.AddScoped<IDeploymentConsentStore>(sp => new GrantDeploymentConsentStore(sp.GetRequiredService<ReeveDbContext>()));
        return services.BuildServiceProvider();
    }

    private static PluginGrantRestoreJob Job(ServiceProvider provider)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(StagedAt.AddMinutes(5));
        return new PluginGrantRestoreJob(provider.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<PluginGrantRestoreJob>.Instance);
    }

    [Fact]
    public async Task A_rolled_back_update_gets_the_grant_in_force_before_it_and_announces_the_change()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var pluginTypeId = $"acme.restore{Guid.NewGuid():N}";
        var grant = await SeedStagedAsync(db, pluginTypeId);
        updates.RolloutOutcomeAsync(pluginTypeId, ToVersion, StagedAt, Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(PluginUpdateOutcomeState.RolledBack, FromVersion, ToVersion, null));
        await using var provider = Provider(db);

        await Job(provider).RunOnceAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), CancellationToken.None);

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
        await using var provider = Provider(db);
        await using var ownerConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await ownerConnection.OpenAsync();
        await using var ownerTransaction = await ownerConnection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
            "SELECT 1 FROM integration.plugin_grants WHERE \"Id\" = @id FOR UPDATE", ownerConnection, ownerTransaction))
        {
            hold.Parameters.AddWithValue("id", grant.Id);
            await hold.ExecuteScalarAsync();
        }

        var settle = Job(provider).SettleAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), grant.Id, CancellationToken.None);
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

        settled.Settlement.Should().Be(StagedUpdateGrantSettlement.Pending);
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
