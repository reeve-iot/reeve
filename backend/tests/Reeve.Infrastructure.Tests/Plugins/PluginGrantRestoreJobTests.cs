using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginGrantRestoreJobTests : IDisposable
{
    private const string PluginTypeId = "acme.agent";
    private const string ToVersion = "2.0.0";
    private static readonly DateTimeOffset StagedAt = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase($"grant-restore-{Guid.NewGuid()}")
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);
    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IClusterBus bus = Substitute.For<IClusterBus>();
    private readonly IWorkloadConsentEnforcer consent = Substitute.For<IWorkloadConsentEnforcer>();
    private readonly ServiceProvider provider;
    private readonly Guid grantId;
    private readonly Guid repositoryId;

    public PluginGrantRestoreJobTests()
    {
        var grant = new PluginGrant(Guid.NewGuid(), PluginTypeId, ["http.outbound", DeploymentGrantPrecedence.DeployCode], [],
            ["*"], StagedAt.AddDays(-1), installedVersion: "1.0.0");
        grant.SetGrantsForUpdate(["http.outbound", DeploymentGrantPrecedence.DeployCode], [], ["config:Field:host"], ToVersion, StagedAt);
        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        grantId = grant.Id;
        repositoryId = grant.RepositoryId;

        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(updates);
        services.AddSingleton(audit);
        services.AddSingleton(bus);
        services.AddSingleton(consent);
        services.AddScoped<IDeploymentConsentStore>(sp => new GrantDeploymentConsentStore(sp.GetRequiredService<ReeveDbContext>()));
        provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        provider.Dispose();
        db.Dispose();
    }

    private PluginGrantRestoreJob Job()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(StagedAt.AddMinutes(5));
        return new PluginGrantRestoreJob(provider.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<PluginGrantRestoreJob>.Instance)
        {
            LockGrantAsync = (context, id, token) => context.PluginGrants.SingleOrDefaultAsync(g => g.Id == id, token),
        };
    }

    private void RolloutEnds(PluginUpdateOutcomeState state) =>
        updates.RolloutOutcomeAsync(PluginTypeId, ToVersion, StagedAt, Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(state, "1.0.0", ToVersion, null));

    private async Task<PluginGrant> StoredAsync()
    {
        db.ChangeTracker.Clear();
        return await db.PluginGrants.AsNoTracking().SingleAsync(g => g.Id == grantId);
    }

    [Fact]
    public async Task A_rolled_back_update_is_restored_saved_and_then_announced()
    {
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);

        await Job().RunOnceAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), CancellationToken.None);

        var stored = await StoredAsync();
        stored.GrantedHosts().Should().Equal(["*"]);
        stored.UpdateRestorePointJson.Should().BeNull();
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == StagedUpdateGrant.RestoredAuditAction), Arg.Any<CancellationToken>());
        await consent.Received(1).EnforceModuleAsync(PluginTypeId, Arg.Any<CancellationToken>());
        await bus.Received(1).PublishAsync(ClusterChannels.WorkloadReconcileRequest,
            Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Every_pass_retries_the_consent_of_held_plugin_instances_even_after_a_retry_failed()
    {
        updates.EndedSinceAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new List<PluginUpdateEnded>());
        consent.RetryHeldAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException(new InvalidOperationException("db down (test)")),
            _ => Task.CompletedTask);
        var job = Job();
        var owner = new TestOwnedContext(PluginGrantRestoreJob.Key);

        await job.RunOnceAsync(owner, CancellationToken.None);
        await job.RunOnceAsync(owner, CancellationToken.None);

        await consent.Received(2).RetryHeldAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consent_is_enforced_once_for_the_type_of_an_update_that_ended_whatever_its_outcome()
    {
        var instance = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Agent", isEnabled: false, StagedAt.AddDays(-1));
        db.PluginInstances.Add(instance);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        RolloutEnds(PluginUpdateOutcomeState.InProgress);
        var endedAt = StagedAt.AddMinutes(4);
        updates.EndedSinceAsync(Arg.Is<DateTimeOffset>(since => since < endedAt), Arg.Any<CancellationToken>())
            .Returns(new List<PluginUpdateEnded> { new(instance.Id, endedAt) });
        updates.EndedSinceAsync(Arg.Is<DateTimeOffset>(since => since >= endedAt), Arg.Any<CancellationToken>())
            .Returns(new List<PluginUpdateEnded>());
        var job = Job();
        var owner = new TestOwnedContext(PluginGrantRestoreJob.Key);

        await job.RunOnceAsync(owner, CancellationToken.None);
        await job.RunOnceAsync(owner, CancellationToken.None);

        await consent.Received(1).EnforceModuleAsync(PluginTypeId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_ended_update_that_lands_after_a_newer_one_was_seen_is_still_enforced()
    {
        var first = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Agent", isEnabled: true, StagedAt.AddDays(-1));
        var late = new PluginInstance(Guid.NewGuid(), "acme.other", "Other", isEnabled: true, StagedAt.AddDays(-1));
        db.PluginInstances.AddRange(first, late);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        RolloutEnds(PluginUpdateOutcomeState.InProgress);
        var seen = new PluginUpdateEnded(first.Id, StagedAt.AddMinutes(4));
        var landedLater = new PluginUpdateEnded(late.Id, StagedAt.AddMinutes(3));
        updates.EndedSinceAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new List<PluginUpdateEnded> { seen }, new List<PluginUpdateEnded> { seen, landedLater });
        var job = Job();
        var owner = new TestOwnedContext(PluginGrantRestoreJob.Key);

        await job.RunOnceAsync(owner, CancellationToken.None);
        await job.RunOnceAsync(owner, CancellationToken.None);

        await consent.Received(1).EnforceModuleAsync(PluginTypeId, Arg.Any<CancellationToken>());
        await consent.Received(1).EnforceModuleAsync("acme.other", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_enforcement_after_an_ended_update_is_retried_on_the_next_pass()
    {
        var instance = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Agent", isEnabled: true, StagedAt.AddDays(-1));
        db.PluginInstances.Add(instance);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        RolloutEnds(PluginUpdateOutcomeState.InProgress);
        var endedAt = StagedAt.AddMinutes(4);
        updates.EndedSinceAsync(Arg.Is<DateTimeOffset>(since => since < endedAt), Arg.Any<CancellationToken>())
            .Returns(new List<PluginUpdateEnded> { new(instance.Id, endedAt) });
        updates.EndedSinceAsync(Arg.Is<DateTimeOffset>(since => since >= endedAt), Arg.Any<CancellationToken>())
            .Returns(new List<PluginUpdateEnded>());
        consent.EnforceModuleAsync(PluginTypeId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("database hiccup")), Task.CompletedTask);
        var job = Job();
        var owner = new TestOwnedContext(PluginGrantRestoreJob.Key);

        await job.RunOnceAsync(owner, CancellationToken.None);
        await job.RunOnceAsync(owner, CancellationToken.None);
        await job.RunOnceAsync(owner, CancellationToken.None);

        await consent.Received(2).EnforceModuleAsync(PluginTypeId, Arg.Any<CancellationToken>());
    }

    private static ConsentedDeploymentProfile Profile(bool privileged) => new(
        new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["controller"] = new() { Kind = WorkloadKind.Service, Privileged = privileged },
        });

    private async Task StageConsentAsync(ConsentedDeploymentProfile prior, ConsentedDeploymentProfile staged)
    {
        var store = new GrantDeploymentConsentStore(db);
        var grant = await db.PluginGrants.SingleAsync(g => g.Id == grantId);
        (await store.SetProfileAsync(repositoryId, PluginTypeId, staged, StagedAt, default)).Should().BeTrue();
        grant.NoteUpdateConsent(ConsentColumnJson.SerializeProfileOrEmpty(prior), ConsentColumnJson.SerializeProfileOrEmpty(staged));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private async Task<ConsentedDeploymentProfile?> ConsentAsync()
    {
        db.ChangeTracker.Clear();
        return await new GrantDeploymentConsentStore(db).GetProfileAsync(repositoryId, PluginTypeId, default);
    }

    [Theory]
    [InlineData(PluginUpdateOutcomeState.RolledBack)]
    [InlineData(PluginUpdateOutcomeState.Abandoned)]
    public async Task An_update_that_ended_without_committing_gets_back_the_consent_it_replaced(PluginUpdateOutcomeState state)
    {
        await StageConsentAsync(Profile(privileged: false), Profile(privileged: true));
        RolloutEnds(state);

        await Job().SettleAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), grantId, CancellationToken.None);

        (await ConsentAsync())!.Workloads["controller"].Privileged.Should().BeFalse();
    }

    [Fact]
    public async Task A_committed_update_keeps_the_consent_it_recorded()
    {
        await StageConsentAsync(Profile(privileged: false), Profile(privileged: true));
        RolloutEnds(PluginUpdateOutcomeState.Completed);

        await Job().SettleAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), grantId, CancellationToken.None);

        (await ConsentAsync())!.Workloads["controller"].Privileged.Should().BeTrue();
    }

    [Fact]
    public async Task A_consent_changed_after_staging_is_not_undone_by_the_rollback()
    {
        await StageConsentAsync(Profile(privileged: false), Profile(privileged: true));
        var later = Profile(privileged: true) with
        {
            AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["controller"] = ["lan-b"] },
        };
        (await new GrantDeploymentConsentStore(db).SetProfileAsync(repositoryId, PluginTypeId, later, StagedAt.AddMinutes(1), default))
            .Should().BeTrue();
        await db.SaveChangesAsync();
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);

        await Job().SettleAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), grantId, CancellationToken.None);

        (await ConsentAsync())!.AttachmentNames["controller"].Should().Equal(["lan-b"]);
    }

    [Fact]
    public async Task A_rollout_still_running_writes_nothing_and_announces_nothing()
    {
        RolloutEnds(PluginUpdateOutcomeState.InProgress);

        var settled = await Job().SettleAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), grantId, CancellationToken.None);

        settled.Settlement.Should().Be(StagedUpdateGrantSettlement.Pending);
        var stored = await StoredAsync();
        stored.GrantedHosts().Should().Equal(["config:Field:host"]);
        stored.UpdateRestorePoint().Should().NotBeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await bus.DidNotReceiveWithAnyArgs().PublishAsync<WorkloadReconcileRequestMessage>(default!, default!, default);
    }

    [Fact]
    public async Task A_committed_update_drops_the_point_without_announcing_a_restore()
    {
        RolloutEnds(PluginUpdateOutcomeState.Completed);

        var settled = await Job().SettleAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), grantId, CancellationToken.None);

        settled.Settlement.Should().Be(StagedUpdateGrantSettlement.Dropped);
        var stored = await StoredAsync();
        stored.GrantedHosts().Should().Equal(["config:Field:host"]);
        stored.UpdateRestorePointJson.Should().BeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_replica_that_lost_the_kind_writes_nothing()
    {
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);
        var owner = new TestOwnedContext(PluginGrantRestoreJob.Key);
        owner.Revoke();

        var act = () => Job().RunOnceAsync(owner, CancellationToken.None);

        await act.Should().ThrowAsync<OwnershipLostException>();
        var stored = await StoredAsync();
        stored.GrantedHosts().Should().Equal(["config:Field:host"]);
        stored.UpdateRestorePoint().Should().NotBeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_lost_reconcile_nudge_does_not_undo_the_restore()
    {
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);
        bus.PublishAsync(Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("bus down")));

        var settled = await Job().SettleAsync(new TestOwnedContext(PluginGrantRestoreJob.Key), grantId, CancellationToken.None);

        settled.Settlement.Should().Be(StagedUpdateGrantSettlement.Restored);
        (await StoredAsync()).GrantedHosts().Should().Equal(["*"]);
    }
}
