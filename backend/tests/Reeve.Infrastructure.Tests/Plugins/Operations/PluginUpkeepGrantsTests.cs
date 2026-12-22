using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Plugins.Operations;

public sealed class PluginUpkeepGrantsTests : IDisposable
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
    private readonly IWorkloadConsentEnforcer enforcer = Substitute.For<IWorkloadConsentEnforcer>();
    private readonly Guid grantId;
    private readonly Guid repositoryId;

    public PluginUpkeepGrantsTests()
    {
        var grant = new PluginGrant(Guid.NewGuid(), PluginTypeId, ["http.outbound", DeploymentGrantPrecedence.DeployCode], [],
            ["*"], StagedAt.AddDays(-1), installedVersion: "1.0.0");
        grant.SetGrantsForUpdate(["http.outbound", DeploymentGrantPrecedence.DeployCode], [], ["config:Field:host"], ToVersion, StagedAt);
        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        grantId = grant.Id;
        repositoryId = grant.RepositoryId;
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_rolled_back_update_is_restored_saved_and_then_announced()
    {
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);

        await SettleAsync();

        var stored = await StoredAsync();
        stored.GrantedHosts().Should().Equal("*");
        stored.UpdateRestorePointJson.Should().BeNull();
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == StagedUpdateGrant.RestoredAuditAction), Arg.Any<CancellationToken>());
        await enforcer.Received(1).EnforceModuleAsync(PluginTypeId, Arg.Any<CancellationToken>());
        await bus.Received(1).PublishAsync(ClusterChannels.WorkloadReconcileRequest,
            Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PluginUpdateOutcomeState.RolledBack)]
    [InlineData(PluginUpdateOutcomeState.Abandoned)]
    public async Task An_update_that_ended_without_committing_gets_back_the_consent_it_replaced(PluginUpdateOutcomeState state)
    {
        await StageConsentAsync(Profile(privileged: false), Profile(privileged: true));
        RolloutEnds(state);

        await SettleAsync();

        (await ConsentAsync())!.Workloads["controller"].Privileged.Should().BeFalse();
    }

    [Fact]
    public async Task A_committed_update_keeps_its_grant_and_consent_and_announces_nothing()
    {
        await StageConsentAsync(Profile(privileged: false), Profile(privileged: true));
        RolloutEnds(PluginUpdateOutcomeState.Completed);

        (await SettleAsync()).Settlement.Should().Be(StagedUpdateGrantSettlement.Dropped);

        (await ConsentAsync())!.Workloads["controller"].Privileged.Should().BeTrue();
        var stored = await StoredAsync();
        stored.GrantedHosts().Should().Equal("config:Field:host");
        stored.UpdateRestorePointJson.Should().BeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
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

        await SettleAsync();

        (await ConsentAsync())!.AttachmentNames["controller"].Should().Equal("lan-b");
    }

    [Fact]
    public async Task A_rollout_still_running_writes_nothing_and_announces_nothing()
    {
        RolloutEnds(PluginUpdateOutcomeState.InProgress);

        (await SettleAsync()).Settlement.Should().Be(StagedUpdateGrantSettlement.Pending);

        var stored = await StoredAsync();
        stored.GrantedHosts().Should().Equal("config:Field:host");
        stored.UpdateRestorePoint().Should().NotBeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await bus.DidNotReceiveWithAnyArgs().PublishAsync<WorkloadReconcileRequestMessage>(default!, default!, default);
    }

    [Fact]
    public async Task A_lost_reconcile_request_does_not_undo_the_restore()
    {
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);
        bus.PublishAsync(Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("bus down")));

        (await SettleAsync()).Settlement.Should().Be(StagedUpdateGrantSettlement.Restored);

        (await StoredAsync()).GrantedHosts().Should().Equal("*");
    }

    private Task<StagedUpdateGrantSettled> SettleAsync() =>
        new PluginUpkeepGrants(
            db, updates, new GrantDeploymentConsentStore(db), enforcer, audit, bus, new FakeTimeProvider(StagedAt.AddMinutes(5)),
            NullLogger<PluginUpkeepGrants>.Instance)
        {
            LockGrantAsync = (id, token) => db.PluginGrants.SingleOrDefaultAsync(grant => grant.Id == id, token),
        }.SettleAsync(grantId, StagedUpdateGrant.UnobservedRolloutLimit, CancellationToken.None);

    private void RolloutEnds(PluginUpdateOutcomeState state) =>
        updates.RolloutOutcomeAsync(PluginTypeId, ToVersion, StagedAt, Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(state, "1.0.0", ToVersion, null));

    private async Task<PluginGrant> StoredAsync()
    {
        db.ChangeTracker.Clear();
        return await db.PluginGrants.AsNoTracking().SingleAsync(grant => grant.Id == grantId);
    }

    private static ConsentedDeploymentProfile Profile(bool privileged) => new(
        new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["controller"] = new() { Kind = WorkloadKind.Service, Privileged = privileged },
        });

    private async Task StageConsentAsync(ConsentedDeploymentProfile prior, ConsentedDeploymentProfile staged)
    {
        var store = new GrantDeploymentConsentStore(db);
        var grant = await db.PluginGrants.SingleAsync(row => row.Id == grantId);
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
}
