using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class StagedUpdateGrantTests
{
    private const string PluginTypeId = "acme.agent";
    private static readonly DateTimeOffset StagedAt = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SoonAfter = StagedAt.AddMinutes(5);

    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IDeploymentConsentStore consent = Substitute.For<IDeploymentConsentStore>();

    private static PluginGrant StagedFromAnyHostToConfigToken(out PluginGrantBeforeStagedUpdate before)
    {
        var grant = new PluginGrant(Guid.NewGuid(), PluginTypeId, ["http.outbound"], [], ["*"], StagedAt.AddDays(-1),
            installedVersion: "1.0.0");
        before = grant.SetGrantsForUpdate(["http.outbound"], [], ["config:Field:host"], "2.0.0", StagedAt);
        return grant;
    }

    private static PluginGrant StagedFromAnyHostToConfigToken() => StagedFromAnyHostToConfigToken(out _);

    private void RolloutEnds(PluginUpdateOutcomeState? state) =>
        updates.RolloutOutcomeAsync(PluginTypeId, "2.0.0", StagedAt, Arg.Any<CancellationToken>())
            .Returns(state is { } s ? new PluginUpdateOutcome(s, "1.0.0", "2.0.0", null) : null);

    private Task<StagedUpdateGrantSettled> SettleAsync(PluginGrant grant, DateTimeOffset? now = null) =>
        StagedUpdateGrant.SettleAsync(grant, updates, consent, now ?? SoonAfter, StagedUpdateGrant.UnobservedRolloutLimit, CancellationToken.None);

    [Theory]
    [InlineData(PluginUpdateOutcomeState.RolledBack)]
    [InlineData(PluginUpdateOutcomeState.Abandoned)]
    [InlineData(PluginUpdateOutcomeState.RollbackFailed)]
    public async Task An_update_that_ended_without_committing_gets_back_the_grant_in_force_before_it(PluginUpdateOutcomeState state)
    {
        var grant = StagedFromAnyHostToConfigToken();
        RolloutEnds(state);

        (await SettleAsync(grant)).Settlement.Should().Be(StagedUpdateGrantSettlement.Restored);

        grant.GrantedHosts().Should().Equal(["*"]);
        grant.UpdateRestorePointJson.Should().BeNull();
    }

    [Fact]
    public async Task A_committed_update_keeps_the_new_grant_and_drops_the_restore_point()
    {
        var grant = StagedFromAnyHostToConfigToken();
        RolloutEnds(PluginUpdateOutcomeState.Completed);

        (await SettleAsync(grant)).Settlement.Should().Be(StagedUpdateGrantSettlement.Dropped);

        grant.GrantedHosts().Should().Equal(["config:Field:host"]);
        grant.UpdateRestorePointJson.Should().BeNull();
    }

    [Fact]
    public async Task A_point_taken_under_a_release_that_is_no_longer_installed_is_dropped_without_restoring()
    {
        var grant = StagedFromAnyHostToConfigToken();
        var point = grant.UpdateRestorePointJson;
        grant.SetInstalledVersion("3.0.0", SoonAfter);
        typeof(PluginGrant).GetProperty(nameof(PluginGrant.UpdateRestorePointJson))!.SetValue(grant, point);
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);

        (await SettleAsync(grant)).Settlement.Should().Be(StagedUpdateGrantSettlement.Dropped);

        grant.GrantedHosts().Should().Equal(["config:Field:host"]);
        grant.UpdateRestorePointJson.Should().BeNull();
        await updates.DidNotReceiveWithAnyArgs().RolloutOutcomeAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(PluginUpdateOutcomeState.InProgress)]
    [InlineData(null)]
    public async Task An_update_still_running_or_not_yet_observed_is_left_alone(PluginUpdateOutcomeState? state)
    {
        var grant = StagedFromAnyHostToConfigToken();
        RolloutEnds(state);

        (await SettleAsync(grant)).Settlement.Should().Be(StagedUpdateGrantSettlement.Pending);

        grant.GrantedHosts().Should().Equal(["config:Field:host"]);
        grant.UpdateRestorePoint().Should().NotBeNull();
    }

    [Fact]
    public async Task A_rollout_never_observed_within_the_limit_gets_back_the_grant_in_force_before_it()
    {
        var grant = StagedFromAnyHostToConfigToken();
        RolloutEnds(null);

        var settled = await SettleAsync(grant, StagedAt + StagedUpdateGrant.UnobservedRolloutLimit);

        settled.Settlement.Should().Be(StagedUpdateGrantSettlement.Restored);
        settled.Outcome.Should().Be(StagedUpdateGrant.NotObservedOutcome);
        grant.GrantedHosts().Should().Equal(["*"]);
    }

    [Fact]
    public async Task A_point_stays_pending_while_any_rollout_of_the_type_is_open()
    {
        var grant = StagedFromAnyHostToConfigToken();
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);
        updates.ForTypeAsync(PluginTypeId, Arg.Any<CancellationToken>())
            .Returns(new ActivePluginUpdate(Guid.NewGuid(), "3.0.0", SoonAfter));

        (await SettleAsync(grant)).Settlement.Should().Be(StagedUpdateGrantSettlement.Pending);

        grant.GrantedHosts().Should().Equal(["config:Field:host"]);
        grant.UpdateRestorePoint().Should().NotBeNull();
    }

    [Fact]
    public async Task A_restage_after_a_rollback_is_judged_by_its_own_rollout_not_the_rolled_back_one()
    {
        var grant = StagedFromAnyHostToConfigToken();
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);
        grant.SetGrantsForUpdate(["http.outbound"], [], ["config:Field:host"], "2.0.0", SoonAfter);
        updates.RolloutOutcomeAsync(PluginTypeId, "2.0.0", SoonAfter, Arg.Any<CancellationToken>())
            .Returns((PluginUpdateOutcome?)null);

        (await SettleAsync(grant, SoonAfter.AddSeconds(15))).Settlement.Should().Be(StagedUpdateGrantSettlement.Pending);

        grant.GrantedHosts().Should().Equal(["config:Field:host"]);
        grant.UpdateRestorePoint()!.PriorHosts.Should().Equal(["*"]);
    }

    [Fact]
    public async Task A_grant_changed_by_an_older_build_after_staging_is_kept_when_the_update_rolls_back()
    {
        var grant = StagedFromAnyHostToConfigToken();
        RolloutEnds(PluginUpdateOutcomeState.RolledBack);
        var restorePoint = grant.UpdateRestorePointJson;
        grant.SetGrants(["http.outbound"], [], ["api.example.com"], SoonAfter);
        typeof(PluginGrant).GetProperty(nameof(PluginGrant.UpdateRestorePointJson))!.SetValue(grant, restorePoint);

        (await SettleAsync(grant)).Settlement.Should().Be(StagedUpdateGrantSettlement.Kept);

        grant.GrantedHosts().Should().Equal(["api.example.com"]);
        grant.UpdateRestorePointJson.Should().BeNull();
    }

    [Fact]
    public async Task A_staging_that_failed_before_its_rollout_started_is_undone()
    {
        var grant = StagedFromAnyHostToConfigToken(out var before);
        RolloutEnds(null);
        var saved = 0;

        await StagedUpdateGrant.UndoUnlessStartedAsync(grant, before, updates, _ => { saved++; return Task.CompletedTask; },
            audit, null, "2.0.0", NullLogger.Instance);

        saved.Should().Be(1);
        grant.GrantedHosts().Should().Equal(["*"]);
        grant.UpdateRestorePointJson.Should().BeNull();
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == StagedUpdateGrant.RestoredAuditAction), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PluginUpdateOutcomeState.InProgress)]
    [InlineData(PluginUpdateOutcomeState.RolledBack)]
    public async Task A_staging_that_failed_after_its_rollout_started_keeps_the_staged_grant_for_the_settle(PluginUpdateOutcomeState state)
    {
        var grant = StagedFromAnyHostToConfigToken(out var before);
        RolloutEnds(state);
        var saved = 0;

        await StagedUpdateGrant.UndoUnlessStartedAsync(grant, before, updates, _ => { saved++; return Task.CompletedTask; },
            audit, null, "2.0.0", NullLogger.Instance);

        saved.Should().Be(0);
        grant.GrantedHosts().Should().Equal(["config:Field:host"]);
        grant.UpdateRestorePoint().Should().NotBeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }
}
