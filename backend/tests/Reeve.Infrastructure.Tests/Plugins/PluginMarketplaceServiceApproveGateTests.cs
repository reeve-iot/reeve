using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginMarketplaceServiceApproveGateTests : IDisposable
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private readonly ReeveDbContext db;
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private const string PluginTypeId = "matter";
    private const string ParkedVersion = "2.0.0";

    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IPluginRepositoryService repoService = Substitute.For<IPluginRepositoryService>();
    private readonly IWorkloadUpdateReviewService reviewService = Substitute.For<IWorkloadUpdateReviewService>();

    public PluginMarketplaceServiceApproveGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);
        TestPoolRows.AddDefault(db);

        audit.WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => db.Dispose();

    private void SeedParked(bool hasDeployment)
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Matter", isEnabled: true, DateTimeOffset.UnixEpoch));

        var manifest = hasDeployment
            ? $"{{\"pluginTypeId\":\"{PluginTypeId}\",\"displayName\":\"Matter\",\"capabilities\":[\"lighting\"]," +
              "\"deployment\":{\"workloads\":[{\"id\":\"bridge\"}]}}"
            : $"{{\"pluginTypeId\":\"{PluginTypeId}\",\"displayName\":\"Matter\",\"capabilities\":[\"lighting\"]}}";

        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve-plugin-matter", "Matter", null,
            true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, ParkedVersion,
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.dll", new string('a', 64), isYanked: false,
            DateTimeOffset.UnixEpoch));

        var sub = new PluginAutoUpdateSubscription(Guid.NewGuid(), PluginTypeId, repoId, "1.0.0",
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        sub.SetPendingApproval(ParkedVersion, "[{\"Code\":\"security_escalation\",\"Severity\":\"High\"}]",
            DateTimeOffset.UnixEpoch);
        db.PluginAutoUpdateSubscriptions.Add(sub);

        db.SaveChanges();
    }

    private void GrantCodes(params string[] codes)
    {
        var held = new HashSet<string>(codes, StringComparer.OrdinalIgnoreCase);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(codes));
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var code = ci.ArgAt<string>(1);
                return held.Contains(code)
                    ? Task.CompletedTask
                    : throw new PermissionDeniedException(code);
            });
    }

    private void DiffReturns(WorkloadUpdateDiffResponse response)
    {
        var review = new WorkloadUpdateReview { Response = response with
        {
            ModuleInstanceId = instanceId,
            Instances = [new WorkloadUpdateInstanceReview { ModuleInstanceId = instanceId, Ok = response.Ok,
                Error = response.Error, RequiresApprove = response.RequiresApprove, Workloads = response.Workloads }],
        } };
        reviewService.ReviewTypeAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string>(), Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(review));
    }

    private static WorkloadUpdateDiffResponse EscalatingDiff() => new()
    {
        Ok = true,
        ModuleInstanceId = Guid.NewGuid(),
        ToVersion = ParkedVersion,
        AnySecurityEscalation = true,
        RequiresApprove = true,
    };

    private static WorkloadUpdateDiffResponse NonEscalatingDiff() => new()
    {
        Ok = true,
        ModuleInstanceId = Guid.NewGuid(),
        ToVersion = ParkedVersion,
        RequiresApprove = false,
    };

    private static WorkloadUpdateDiffResponse NewRequiredParamsDiff() => new()
    {
        Ok = true,
        ModuleInstanceId = Guid.NewGuid(),
        ToVersion = ParkedVersion,
        AnyNewRequiredParameters = true,
        RequiresApprove = false,
    };

    private PluginMarketplaceService Service() =>
        new(db, authz, audit, new FixedClock(DateTimeOffset.UnixEpoch), repoService,
            NullLogger<PluginMarketplaceService>.Instance, reviewService, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    private static DeploymentManifest PrivilegedDeployment() => new()
    {
        SchemaVersion = 1,
        Workloads =
        [
            new WorkloadManifest
            {
                Id = "bridge",
                DisplayName = "Bridge",
                Image = new WorkloadImage { Ref = "registry.example/reeve-plugin-matter", Digest = "sha256:" + new string('a', 64) },
                Kind = WorkloadKind.Service,
                Privileges = new WorkloadPrivileges { Privileged = true },
                Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            },
        ],
    };

    [Fact]
    public async Task Escalating_deployment_approve_WITHOUT_workloads_approve_is_denied()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);
        DiffReturns(EscalatingDiff());

        var act = () => Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>(
            "approving a privilege-escalating deployment update requires workloads.approve");
        await repoService.DidNotReceive().InstallApprovedUpdateAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approve_uses_type_review_for_the_gate_instead_of_a_clean_oldest_instance_review()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);
        var typeDiff = EscalatingDiff() with
        {
            ModuleInstanceId = instanceId,
            Instances = [new WorkloadUpdateInstanceReview { ModuleInstanceId = instanceId, Ok = true, RequiresApprove = true }],
        };
        reviewService.ReviewTypeAsync(PluginTypeId, instanceId, ParkedVersion, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateReview { Response = typeDiff });

        var act = () => Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>(
            "the aggregate contains B's escalation even though the oldest instance's diff is clean");
        await reviewService.Received(1).ReviewTypeAsync(
            PluginTypeId, instanceId, ParkedVersion, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>());
        await reviewService.DidNotReceive().ReviewAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>());
        await repoService.DidNotReceive().InstallApprovedUpdateAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approve_of_a_blocked_type_review_still_installs_onto_the_preferred_instance()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        var blocked = WorkloadUpdateDiffResponse.Blocked("B could not be reviewed", instanceId, ParkedVersion) with
        {
            Instances =
            [
                new WorkloadUpdateInstanceReview { ModuleInstanceId = instanceId, Ok = true },
                new WorkloadUpdateInstanceReview { ModuleInstanceId = Guid.NewGuid(), Ok = false, Error = "B could not be reviewed" },
            ],
        };
        reviewService.ReviewTypeAsync(PluginTypeId, instanceId, ParkedVersion, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateReview { Response = blocked });

        await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await repoService.Received(1).InstallApprovedUpdateAsync(
            actorId, repoId, Arg.Is<InstallPluginFromRepositoryRequest>(r => r.InstanceId == instanceId && r.DisplayName == "Matter"), Arg.Any<PluginGrantReading>(),
            cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approve_gate_reads_the_escalation_flag_a_non_preferred_instance_raised_in_the_merged_review()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);
        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (instanceId, new WorkloadUpdateReview { Response = NonEscalatingDiff() with { ModuleInstanceId = instanceId } }),
            (Guid.NewGuid(), new WorkloadUpdateReview { Response = NonEscalatingDiff() with { AnySecurityEscalation = true } }),
        ], instanceId);
        reviewService.ReviewTypeAsync(PluginTypeId, instanceId, ParkedVersion, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateReview { Response = merged.Response });

        var act = () => Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>("the sibling's escalation alone must demand workloads.approve");
        await repoService.DidNotReceiveWithAnyArgs().InstallApprovedUpdateAsync(default, default, default!, default!, default);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task A_decision_on_a_version_other_than_the_parked_one_is_refused_and_changes_nothing(string decision)
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        DiffReturns(NonEscalatingDiff());
        var service = Service();

        var act = () => decision == "approve"
            ? service.ApproveAutoUpdateAsync(actorId, PluginTypeId, "1.9.0", cancellationToken: default)
            : service.RejectAutoUpdateAsync(actorId, PluginTypeId, "1.9.0", cancellationToken: default);

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.PendingVersionChangedReason);
        await repoService.DidNotReceiveWithAnyArgs().InstallApprovedUpdateAsync(default, default, default!, default!, default);
        db.ChangeTracker.Clear();
        var sub = db.PluginAutoUpdateSubscriptions.Single();
        sub.PendingApprovalVersion.Should().Be(ParkedVersion);
        sub.BaselineVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Rejecting_the_reviewed_parked_version_skips_it()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);

        var dto = await Service().RejectAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        dto.PendingApprovalVersion.Should().BeNull();
        dto.BaselineVersion.Should().Be(ParkedVersion);
    }

    [Fact]
    public async Task Escalating_deployment_approve_WITH_workloads_approve_proceeds()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        DiffReturns(EscalatingDiff());

        var dto = await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        dto.PendingApprovalVersion.Should().BeNull("the parked update is cleared once approved");
        await repoService.Received(1).InstallApprovedUpdateAsync(
            actorId, repoId, Arg.Is<InstallPluginFromRepositoryRequest>(r => r.Version == ParkedVersion), Arg.Any<PluginGrantReading>(),
            cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approve_of_an_update_that_only_staged_a_rollout_moves_no_version_until_the_rollout_commits()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        DiffReturns(NonEscalatingDiff());
        repoService.InstallApprovedUpdateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new InstallPluginFromRepositoryResponse(PluginTypeId, ParkedVersion, WorkloadUpdateIntentId: Guid.NewGuid()));

        await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        var sub = db.PluginAutoUpdateSubscriptions.Single();
        sub.BaselineVersion.Should().Be("1.0.0");
        sub.LastAppliedVersion.Should().BeNull();
        sub.PendingApprovalVersion.Should().BeNull();
    }

    [Fact]
    public async Task Approve_of_an_update_that_staged_a_rollout_gives_the_version_a_fresh_budget()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        DiffReturns(NonEscalatingDiff());
        var sub = db.PluginAutoUpdateSubscriptions.Single();
        sub.CountAttempt(ParkedVersion);
        sub.ExhaustAttempts(3);
        repoService.InstallApprovedUpdateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new InstallPluginFromRepositoryResponse(PluginTypeId, ParkedVersion, WorkloadUpdateIntentId: Guid.NewGuid()));

        await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        sub.AutoUpdateAttempts.Should().Be(0, "the attempt is counted when the upkeep closes the operation");
    }

    [Fact]
    public async Task Approve_of_an_update_that_committed_in_the_call_moves_the_versions()
    {
        SeedParked(hasDeployment: false);
        GrantCodes(PermissionCodes.IntegrationsManage);
        repoService.InstallApprovedUpdateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new InstallPluginFromRepositoryResponse(PluginTypeId, ParkedVersion));

        await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        var sub = db.PluginAutoUpdateSubscriptions.Single();
        sub.BaselineVersion.Should().Be(ParkedVersion);
        sub.LastAppliedVersion.Should().Be(ParkedVersion);
    }

    [Fact]
    public async Task Approve_of_a_PRIVILEGED_escalating_parked_update_reaches_the_install_gate_ALLOWED_not_422()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        DiffReturns(EscalatingDiff());

        InstallPluginFromRepositoryRequest? captured = null;
        repoService
            .InstallApprovedUpdateAsync(actorId, repoId, Arg.Do<InstallPluginFromRepositoryRequest>(r => captured = r), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new InstallPluginFromRepositoryResponse(PluginTypeId, ParkedVersion));

        await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        captured.Should().NotBeNull("the approve must reach InstallAsync (not self-refuse before it)");

        var deployment = PrivilegedDeployment();
        WorkloadDeploymentConsent.DeploymentRequiresApproval(deployment)
            .Should().BeTrue("the approved candidate is red-list (privileged) so the install approve+ack gate runs.");

        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
                deploymentRequiresApproval: true,
                callerHoldsApprove: true,
                consentAcknowledged: captured!.WorkloadConsentAcknowledged,
                isAutoUpdate: false)
            .Should().Be(WorkloadApprovalGateResult.Allowed,
                "approving a privileged parked update must carry WorkloadConsentAcknowledged=true so the install gate " +
                "ALLOWS it — the operator consented via the FE privilege-diff dialog and holds workloads.approve; a false " +
                "flag makes the gate throw workload_consent_required (422), so the escalating-parked case can never apply.");
    }

    [Fact]
    public async Task Approve_routes_the_install_as_operator_initiated_so_the_permit_gate_does_not_RE_PARK()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        DiffReturns(EscalatingDiff());
        repoService
            .InstallApprovedUpdateAsync(actorId, repoId, Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new InstallPluginFromRepositoryResponse(PluginTypeId, ParkedVersion));

        var dto = await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        dto.PendingApprovalVersion.Should().BeNull("the approve applied the update and CLEARED the park — it did not re-park.");
        await repoService.Received(1).InstallApprovedUpdateAsync(
            actorId, repoId, Arg.Is<InstallPluginFromRepositoryRequest>(r => r.Version == ParkedVersion), Arg.Any<PluginGrantReading>(),
            cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NonEscalating_deployment_approve_needs_only_integrations_manage()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);
        DiffReturns(NonEscalatingDiff());

        var dto = await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        dto.PendingApprovalVersion.Should().BeNull();
        await repoService.Received(1).InstallApprovedUpdateAsync(
            actorId, repoId, Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>());
        await authz.DidNotReceive().EnsurePermissionAsync(
            Arg.Any<Guid>(), PermissionCodes.WorkloadsApprove, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NonDeployment_approve_needs_only_integrations_manage_and_never_diffs()
    {
        SeedParked(hasDeployment: false);
        GrantCodes(PermissionCodes.IntegrationsManage);

        var dto = await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        dto.PendingApprovalVersion.Should().BeNull();
        await repoService.Received(1).InstallApprovedUpdateAsync(
            actorId, repoId, Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>());
        await reviewService.DidNotReceiveWithAnyArgs().ReviewTypeAsync(default!, default, default!, default, default);
        await authz.DidNotReceive().EnsurePermissionAsync(
            Arg.Any<Guid>(), PermissionCodes.WorkloadsApprove, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approve_of_a_new_required_parameters_update_is_REFUSED_with_a_stable_reason()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove);
        DiffReturns(NewRequiredParamsDiff());

        var act = () => Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>(
            "approving an update that needs a new required parameter would stage a misconfigured spec — refuse it.");
        ex.Which.Reason.Should().Be("new_required_parameters");

        await repoService.DidNotReceive().InstallApprovedUpdateAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Protocol_floor_raise_only_approve_needs_only_integrations_manage_not_workloads_approve()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);
        DiffReturns(new WorkloadUpdateDiffResponse
        {
            Ok = true,
            ModuleInstanceId = instanceId,
            ToVersion = ParkedVersion,
            AnySecurityEscalation = false,
            AnyProtocolFloorRaised = true,
            AnyAddedWorkloadRequiresApproval = false,
            RequiresApprove = true,
        });

        var dto = await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        dto.PendingApprovalVersion.Should().BeNull("a non-privileged protocol-floor-raise park is integrations.manage-approvable.");
        await repoService.Received(1).InstallApprovedUpdateAsync(
            actorId, repoId, Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>());
        await authz.DidNotReceive().EnsurePermissionAsync(
            Arg.Any<Guid>(), PermissionCodes.WorkloadsApprove, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Uncomputable_diff_on_deployment_approve_fails_closed_and_demands_approve()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);
        DiffReturns(WorkloadUpdateDiffResponse.Blocked("planner exploded", instanceId, ParkedVersion));

        var act = () => Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>(
            "a blocked/uncomputable diff must fail closed and demand workloads.approve, not silently approve");
        await repoService.DidNotReceive().InstallApprovedUpdateAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<PluginGrantReading>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unparseable_candidate_manifest_is_treated_deployment_bearing_and_engages_the_gate()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Matter", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve-plugin-matter", "Matter", null,
            true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, ParkedVersion,
            DateTimeOffset.UnixEpoch, "not-json-at-all", "https://example.com/a.dll", new string('a', 64),
            isYanked: false, DateTimeOffset.UnixEpoch));
        var sub = new PluginAutoUpdateSubscription(Guid.NewGuid(), PluginTypeId, repoId, "1.0.0",
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        sub.SetPendingApproval(ParkedVersion, "[]", DateTimeOffset.UnixEpoch);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        db.SaveChanges();

        GrantCodes(PermissionCodes.IntegrationsManage);
        DiffReturns(WorkloadUpdateDiffResponse.Blocked("unparseable", instanceId, ParkedVersion));

        var act = () => Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>(
            "an unparseable candidate manifest must be treated as deployment-bearing (fail-closed), not skipped.");
    }

    [Fact]
    public async Task Deployment_approve_for_a_type_with_NO_instance_fails_closed()
    {
        SeedParked(hasDeployment: true);
        db.PluginInstances.RemoveRange(db.PluginInstances);
        db.SaveChanges();
        GrantCodes(PermissionCodes.IntegrationsManage);
        reviewService.ReviewTypeAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string>(), Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WorkloadUpdateReview { Response = WorkloadUpdateDiffResponse.Blocked("no instances", instanceId, ParkedVersion) }));

        var act = () => Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>(
            "with no instance there is nothing to diff, so the escalation cannot be ruled out");
        await reviewService.Received(1).ReviewTypeAsync(PluginTypeId, null, ParkedVersion, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>());
        await repoService.DidNotReceiveWithAnyArgs().InstallApprovedUpdateAsync(default, default, default!, default!, default);
    }

    [Fact]
    public async Task Non_deployment_approve_for_a_type_with_NO_instance_proceeds()
    {
        SeedParked(hasDeployment: false);
        db.PluginInstances.RemoveRange(db.PluginInstances);
        db.SaveChanges();
        GrantCodes(PermissionCodes.IntegrationsManage);

        var dto = await Service().ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        dto.PendingApprovalVersion.Should().BeNull("the parked update is cleared once approved");
        await repoService.Received(1).InstallApprovedUpdateAsync(
            actorId, repoId, Arg.Is<InstallPluginFromRepositoryRequest>(r => r.Version == ParkedVersion), Arg.Any<PluginGrantReading>(),
            cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Null_read_service_on_deployment_approve_fails_closed()
    {
        SeedParked(hasDeployment: true);
        GrantCodes(PermissionCodes.IntegrationsManage);

        var service = new PluginMarketplaceService(
            db, authz, audit, new FixedClock(DateTimeOffset.UnixEpoch), repoService,
            NullLogger<PluginMarketplaceService>.Instance, workloadUpdateReview: null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

        var act = () => service.ApproveAutoUpdateAsync(actorId, PluginTypeId, ParkedVersion, cancellationToken: default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>(
            "a null escalation oracle must fail closed and demand workloads.approve, not skip the gate");
    }
}
