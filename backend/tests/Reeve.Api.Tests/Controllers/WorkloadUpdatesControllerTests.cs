using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Xunit;
using WorkloadUpdateDiffResponse = Reeve.Contracts.Workloads.WorkloadUpdateDiffResponse;
using WorkloadUpdateParkedResponse = Reeve.Contracts.Workloads.WorkloadUpdateParkedResponse;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadUpdatesControllerTests
{
    private static readonly Guid InstanceId = Guid.NewGuid();
    private const string ToVersion = "2.6.0";

    private readonly IWorkloadUpdateReadService readService = Substitute.For<IWorkloadUpdateReadService>();
    private readonly IWorkloadUpdateIntentRepository intentRepository = Substitute.For<IWorkloadUpdateIntentRepository>();
    private readonly IWorkloadUpdateAbandonService abandonService = Substitute.For<IWorkloadUpdateAbandonService>();

    private readonly IWorkloadUpdateReviewService reviewService = Substitute.For<IWorkloadUpdateReviewService>();
    private readonly IWorkloadAutoUpdateParkStore parkStore = Substitute.For<IWorkloadAutoUpdateParkStore>();
    private IDeploymentCapabilities capabilities = DeploymentCapabilities.All;
    private readonly IPluginRollActions rollActions = Substitute.For<IPluginRollActions>();
    private readonly Reeve.Application.Plugins.IPluginMarketplaceService marketplace = Substitute.For<Reeve.Application.Plugins.IPluginMarketplaceService>();
    private readonly IWorkloadInstanceRepository workloadInstances = Substitute.For<IWorkloadInstanceRepository>();

    private WorkloadUpdatesController CreateController(Guid? user = null) =>
        new(readService, intentRepository, abandonService, reviewService, parkStore, rollActions, marketplace, capabilities, workloadInstances, NullLogger<WorkloadUpdatesController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = user is { } id
                        ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], "test"))
                        : new ClaimsPrincipal(new ClaimsIdentity()),
                },
            },
        };

    [Fact]
    public void Controller_is_gated_on_the_integrations_manage_policy()
    {
        var policies = typeof(WorkloadUpdatesController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();

        policies.Should().ContainSingle().Which.Should().Be(PermissionCodes.IntegrationsManage);
    }

    [Fact]
    public void No_action_relaxes_the_gate_with_allow_anonymous_or_a_weaker_policy()
    {
        var allowed = new[] { PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove };
        var actions = typeof(WorkloadUpdatesController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        actions.SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false)).Should().BeEmpty();

        actions
            .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false))
            .Select(a => a.Policy)
            .Where(p => p is null || !allowed.Contains(p))
            .Should().BeEmpty();
    }

    [Fact]
    public void Abandon_and_the_plugin_rolls_actions_are_the_only_ones_that_require_workloads_approve()
    {
        var actionsWithApprove = typeof(WorkloadUpdatesController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false)
                .Any(a => a.Policy == PermissionCodes.WorkloadsApprove))
            .Select(m => m.Name)
            .ToList();

        actionsWithApprove.Should().BeEquivalentTo(
        [
            nameof(WorkloadUpdatesController.Abandon),
            nameof(WorkloadUpdatesController.Roll),
            nameof(WorkloadUpdatesController.RetryRoll),
            nameof(WorkloadUpdatesController.GiveUpRoll),
        ]);
    }

    private void ReviewReturns(WorkloadUpdateDiffResponse response)
    {
        reviewService.ReviewTypeForInstanceAsync(InstanceId, ToVersion,
                Arg.Any<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateReview { Response = response });
    }

    [Fact]
    public async Task Preview_delegates_and_returns_200_with_the_diff()
    {
        ReviewReturns(new WorkloadUpdateDiffResponse
        {
            Ok = true,
            ModuleInstanceId = InstanceId,
            ToVersion = ToVersion,
            AnySecurityEscalation = true,
            RequiresApprove = true,
        });

        var result = await CreateController().Preview(InstanceId, ToVersion, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateDiffResponse>().Subject;
        body.Ok.Should().BeTrue();
        body.RequiresApprove.Should().BeTrue();
        await reviewService.Received(1).ReviewTypeForInstanceAsync(InstanceId, ToVersion,
            Arg.Any<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Preview_blocked_result_is_still_200_with_ok_false()
    {
        ReviewReturns(WorkloadUpdateDiffResponse.Blocked("candidate not resolvable", InstanceId, ToVersion));

        var result = await CreateController().Preview(InstanceId, ToVersion, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateDiffResponse>().Subject;
        body.Ok.Should().BeFalse("a blocked diff is a valid preview state, not an HTTP error");
        body.Workloads.Should().BeEmpty();
    }

    [Fact]
    public async Task Preview_of_an_unknown_plugin_instance_is_404_with_a_problem_body()
    {
        reviewService.ReviewTypeForInstanceAsync(InstanceId, ToVersion,
                Arg.Any<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<WorkloadUpdateReview?>(null));

        var result = await CreateController().Preview(InstanceId, ToVersion, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<NotFoundObjectResult>().Subject;
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Status.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task Preview_missing_instance_or_version_is_400_and_never_calls_the_service()
    {
        var result = await CreateController().Preview(Guid.Empty, "", CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        await reviewService.DidNotReceive().ReviewTypeForInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Preview_over_length_toVersion_is_400_and_never_calls_the_service()
    {
        var overLong = new string('9', 257);

        var result = await CreateController().Preview(InstanceId, overLong, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        await reviewService.DidNotReceive().ReviewTypeForInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Status_delegates_and_returns_200_with_the_intents()
    {
        readService.GetStatusAsync(InstanceId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateStatusResponse
            {
                GroupInstanceId = InstanceId,
                ActiveIntentId = Guid.NewGuid(),
                Intents = [],
            });

        var result = await CreateController().Status(InstanceId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateStatusResponse>()
            .Which.GroupInstanceId.Should().Be(InstanceId);
    }

    [Fact]
    public async Task Status_missing_instance_is_400()
    {
        var result = await CreateController().Status(Guid.Empty, CancellationToken.None);
        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Intent_returns_404_when_the_service_yields_null()
    {
        var intentId = Guid.NewGuid();
        readService.GetIntentAsync(intentId, Arg.Any<CancellationToken>())
            .Returns((WorkloadUpdateIntentResponse?)null);

        var result = await CreateController().Intent(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Intent_returns_200_with_the_detail_when_present()
    {
        var intentId = Guid.NewGuid();
        readService.GetIntentAsync(intentId, Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateIntentResponse
            {
                Id = intentId,
                GroupInstanceId = InstanceId,
                ToVersion = ToVersion,
                Phase = "RolledBack",
                Direction = "RollingBack",
                Outcome = "RolledBack",
                IsTerminal = true,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                PhaseEnteredAtUtc = DateTimeOffset.UtcNow,
            });

        var result = await CreateController().Intent(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateIntentDetailResponse>()
            .Which.Id.Should().Be(intentId);
    }

    [Fact]
    public async Task Intent_projects_the_current_stage_working_detail_from_its_journal()
    {
        var intentId = Guid.NewGuid();
        const string workingDetail = "waiting for its turn: instance A12 (member 1 of 2) is at stage 'stage.health-gate'";
        var now = DateTimeOffset.UtcNow;
        var entity = WorkloadUpdateIntent.Create(
            intentId, InstanceId, "1.0.0", ToVersion, now, new WorkloadUpdateCohortPlace(Guid.NewGuid(), 0, 2));
        entity.RecordStageJournal(new PipelineJournal(
            [new StageEntry("stage.params", now, PipelineDirection.Forward, StageEntryState.Working, workingDetail)],
            PipelineDirection.Forward,
            PipelineState.Running));
        readService.GetIntentAsync(intentId, Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateIntentResponse
            {
                Id = intentId,
                GroupInstanceId = InstanceId,
                ToVersion = ToVersion,
                Phase = "StagingParams",
                CurrentStage = "stage.params",
                Direction = "Forward",
                Outcome = "InProgress",
                IsTerminal = false,
                CreatedAtUtc = now,
                PhaseEnteredAtUtc = now,
            });
        intentRepository.GetByIdAsync(intentId, Arg.Any<CancellationToken>()).Returns(entity);

        var result = await CreateController().Intent(intentId, CancellationToken.None);

        var response = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateIntentDetailResponse>().Which;
        response.CurrentStageStatus!.State.Should().Be("Working");
        response.CurrentStageStatus.Detail.Should().Be(workingDetail);
        response.CohortSize.Should().Be(2);
    }

    [Fact]
    public async Task Parked_returns_204_when_nothing_is_parked()
    {
        parkStore.GetParkedAsync(InstanceId, Arg.Any<CancellationToken>())
            .Returns((WorkloadUpdateParkedResponse?)null);

        var result = await CreateController().Parked(InstanceId, CancellationToken.None);

        result.Result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task Parked_returns_200_with_the_pending_version_when_parked()
    {
        parkStore.GetParkedAsync(InstanceId, Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateParkedResponse
            {
                ModuleInstanceId = InstanceId,
                PendingApprovalVersion = "2.7.0",
                DetectedAtUtc = DateTimeOffset.UtcNow,
            });

        var result = await CreateController().Parked(InstanceId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateParkedResponse>()
            .Which.PendingApprovalVersion.Should().Be("2.7.0");
    }

    [Fact]
    public async Task Parked_missing_instance_is_400()
    {
        var result = await CreateController().Parked(Guid.Empty, CancellationToken.None);
        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    private static WorkloadUpdateAbandonResult Abandon(
        WorkloadUpdateAbandonStatus status, Guid intentId, WorkloadUpdateOutcome outcome, bool isTerminal, string message)
        => new()
        {
            Status = status,
            IntentId = intentId,
            Outcome = outcome,
            Direction = WorkloadUpdateDirection.RollingBack,
            CurrentStage = "stage.sidecar",
            Phase = "RollingBack",
            IsTerminal = isTerminal,
            Message = message,
        };

    [Fact]
    public async Task Abandon_returns_200_and_reports_that_a_started_rollback_is_not_finished()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.Abandoned, intentId, WorkloadUpdateOutcome.InProgress, false, "rolling back"));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateAbandonResponse>().Subject;
        body.IntentId.Should().Be(intentId);
        body.Phase.Should().Be("RollingBack");
        body.CurrentStage.Should().Be("stage.sidecar");
        body.Direction.Should().Be(nameof(WorkloadUpdateDirection.RollingBack));
        body.Outcome.Should().Be(nameof(WorkloadUpdateOutcome.InProgress));
        body.IsTerminal.Should().BeFalse();
    }

    [Fact]
    public async Task Abandon_returns_200_and_terminal_when_the_rollback_itself_was_abandoned()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.Abandoned, intentId, WorkloadUpdateOutcome.RollbackFailed, true, "not restored"));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateAbandonResponse>().Subject;
        body.IsTerminal.Should().BeTrue();
        body.Outcome.Should().Be(nameof(WorkloadUpdateOutcome.RollbackFailed));
    }

    private static WorkloadUpdateIntentResponse FailingWalk(Guid intentId, DateTimeOffset since) => new()
    {
        Id = intentId,
        GroupInstanceId = InstanceId,
        ToVersion = ToVersion,
        Phase = "SwappingModule",
        Direction = "Forward",
        Outcome = "InProgress",
        IsTerminal = false,
        WalkFault = "the plan could not be built",
        WalkFaultSinceUtc = since,
        CreatedAtUtc = since,
        PhaseEnteredAtUtc = since,
    };

    [Fact]
    public async Task Abandon_of_a_failing_walk_is_recorded_and_answers_200_with_the_library_message()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.Abandoned, intentId, WorkloadUpdateOutcome.InProgress, false, "recorded; the walk ends it"));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateAbandonResponse>()
            .Which.Message.Should().Contain("the walk ends it");
    }

    [Fact]
    public async Task Abandon_of_a_young_walk_fault_is_409_with_the_library_message()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.PastThePointOfNoReturn, intentId, WorkloadUpdateOutcome.InProgress, false,
                "if it still is at 2026-11-21 10:01:00Z, an abandon is taken"));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain("an abandon is taken");
    }

    [Fact]
    public async Task Intent_detail_carries_the_walk_fault_and_when_it_began()
    {
        var intentId = Guid.NewGuid();
        var since = DateTimeOffset.UtcNow.AddMinutes(-3);
        readService.GetIntentAsync(intentId, Arg.Any<CancellationToken>()).Returns(FailingWalk(intentId, since));

        var result = await CreateController().Intent(intentId, CancellationToken.None);

        var response = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadUpdateIntentDetailResponse>().Which;
        response.WalkFault.Should().Be("the plan could not be built");
        response.WalkFaultSinceUtc.Should().Be(since);
    }

    [Fact]
    public async Task Abandon_of_an_unknown_intent_is_404()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateAbandonResult.NotFound(intentId));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Abandon_past_the_point_of_no_return_is_409_and_explains_why()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.PastThePointOfNoReturn, intentId, WorkloadUpdateOutcome.InProgress, false,
                "a certified N+1 may have forward-migrated data"));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain("forward-migrated");
    }

    [Fact]
    public async Task Abandon_of_a_settled_intent_is_409()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.AlreadyTerminal, intentId, WorkloadUpdateOutcome.Completed, true, "settled"));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task An_abandon_that_took_effect_is_recorded_for_the_auto_update_subscription_awaiting_it()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.Abandoned, intentId, WorkloadUpdateOutcome.InProgress, false, "rolling back"));

        await CreateController().Abandon(intentId, CancellationToken.None);

        await marketplace.Received(1).RecordRolloutAbandonedAsync(intentId, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_abandon_that_gave_up_on_a_rollback_is_not_recorded_as_a_requested_rollback()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.Abandoned, intentId, WorkloadUpdateOutcome.RollbackFailed, true, "not restored"));

        await CreateController().Abandon(intentId, CancellationToken.None);

        await marketplace.Received(1).RecordRolloutAbandonedAsync(intentId, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_abandon_that_took_effect_succeeds_even_when_recording_the_decision_fails()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.Abandoned, intentId, WorkloadUpdateOutcome.InProgress, false, "rolling back"));
        marketplace.RecordRolloutAbandonedAsync(intentId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("database unavailable")));

        var result = await CreateController().Abandon(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task An_abandon_that_was_refused_is_not_recorded_as_a_decision()
    {
        var intentId = Guid.NewGuid();
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.AlreadyTerminal, intentId, WorkloadUpdateOutcome.Completed, true, "settled"));

        await CreateController().Abandon(intentId, CancellationToken.None);

        await marketplace.DidNotReceiveWithAnyArgs().RecordRolloutAbandonedAsync(default, default, default);
    }

    private static PluginRollResponse RollOf(Guid intentId, Guid? haltId) => new()
    {
        IntentId = intentId,
        PluginTypeId = "com.example.sink",
        TargetVersion = ToVersion,
        TurnId = Guid.NewGuid(),
        Live = false,
        Released = true,
        Halted = haltId is not null,
        HaltId = haltId,
        GivenUp = false,
    };

    [Fact]
    public async Task Roll_returns_200_with_the_row_and_its_halt_id()
    {
        var intentId = Guid.NewGuid();
        var haltId = Guid.NewGuid();
        rollActions.ReadAsync(intentId, Arg.Any<CancellationToken>()).Returns(new PluginRollActionResult
        {
            Status = PluginRollActionStatus.Ok, Message = "ok", Roll = RollOf(intentId, haltId),
        });

        var result = await CreateController().Roll(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<PluginRollResponse>()
            .Which.HaltId.Should().Be(haltId);
    }

    [Fact]
    public async Task Roll_that_is_not_found_is_404_with_the_reason()
    {
        var intentId = Guid.NewGuid();
        rollActions.ReadAsync(intentId, Arg.Any<CancellationToken>())
            .Returns(PluginRollActionResult.NotFound("belongs to update 42"));

        var result = await CreateController().Roll(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain("belongs to update 42");
    }

    [Fact]
    public async Task Retry_passes_the_shown_halt_id_and_the_caller_and_answers_200()
    {
        var intentId = Guid.NewGuid();
        var haltId = Guid.NewGuid();
        var user = Guid.NewGuid();
        rollActions.RetryAsync(intentId, haltId, user, Arg.Any<CancellationToken>()).Returns(new PluginRollActionResult
        {
            Status = PluginRollActionStatus.Ok, Message = "retried", Roll = RollOf(intentId, null),
        });

        var result = await CreateController(user).RetryRoll(
            intentId, new PluginRollRetryRequest { HaltId = haltId }, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<PluginRollActionResponse>().Subject;
        body.IntentId.Should().Be(intentId);
        body.Message.Should().Be("retried");
        body.Roll!.Halted.Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_retry_is_409_with_the_current_halt_id()
    {
        var intentId = Guid.NewGuid();
        var current = Guid.NewGuid();
        var user = Guid.NewGuid();
        rollActions.RetryAsync(intentId, Arg.Any<Guid>(), user, Arg.Any<CancellationToken>())
            .Returns(PluginRollActionResult.Conflict("not the halt shown now", RollOf(intentId, current)));

        var result = await CreateController(user).RetryRoll(
            intentId, new PluginRollRetryRequest { HaltId = Guid.NewGuid() }, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Contain("not the halt shown now");
        problem.Extensions["currentHaltId"].Should().Be(current);
    }

    [Fact]
    public async Task A_give_up_inside_the_fence_bound_is_409_with_the_time()
    {
        var intentId = Guid.NewGuid();
        var user = Guid.NewGuid();
        var notBefore = new DateTimeOffset(2026, 9, 27, 12, 2, 0, TimeSpan.Zero);
        rollActions.GiveUpAsync(intentId, user, Arg.Any<CancellationToken>()).Returns(
            PluginRollActionResult.Conflict("a fence may still stand") with { NotBeforeUtc = notBefore });

        var result = await CreateController(user).GiveUpRoll(intentId, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["notBeforeUtc"].Should().Be(notBefore);
    }

    [Fact]
    public async Task Give_up_of_an_unknown_update_is_404_and_an_accepted_one_is_200_with_its_message()
    {
        var unknown = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        var user = Guid.NewGuid();
        rollActions.GiveUpAsync(unknown, user, Arg.Any<CancellationToken>())
            .Returns(PluginRollActionResult.NotFound("not found"));
        rollActions.GiveUpAsync(intentId, user, Arg.Any<CancellationToken>()).Returns(new PluginRollActionResult
        {
            Status = PluginRollActionStatus.Ok, Message = "given up, unless the update completes first",
        });

        (await CreateController(user).GiveUpRoll(unknown, CancellationToken.None))
            .Result.Should().BeOfType<NotFoundObjectResult>();
        (await CreateController(user).GiveUpRoll(intentId, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<PluginRollActionResponse>()
            .Which.Message.Should().Contain("unless the update completes first");
    }

    [Fact]
    public async Task Retry_without_a_halt_id_or_a_caller_writes_nothing()
    {
        var intentId = Guid.NewGuid();

        (await CreateController(Guid.NewGuid()).RetryRoll(intentId, new PluginRollRetryRequest { HaltId = Guid.Empty }, CancellationToken.None))
            .Result.Should().BeOfType<BadRequestObjectResult>();
        (await CreateController().RetryRoll(intentId, new PluginRollRetryRequest { HaltId = Guid.NewGuid() }, CancellationToken.None))
            .Result.Should().BeOfType<UnauthorizedObjectResult>();
        (await CreateController().GiveUpRoll(intentId, CancellationToken.None))
            .Result.Should().BeOfType<UnauthorizedObjectResult>();

        await rollActions.DidNotReceiveWithAnyArgs().RetryAsync(default, default, default, default);
        await rollActions.DidNotReceiveWithAnyArgs().GiveUpAsync(default, default, default);
    }

    [Fact]
    public async Task Abandon_is_refused_while_plugin_install_is_switched_off()
    {
        capabilities = DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall);

        var act = () => CreateController(Guid.NewGuid()).Abandon(Guid.NewGuid(), CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
        await abandonService.DidNotReceiveWithAnyArgs().AbandonAsync(default, default, default);
    }

    [Fact]
    public async Task Abandoning_an_application_update_needs_no_plugin_install()
    {
        capabilities = DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall);
        var intentId = Guid.NewGuid();
        var applicationId = Guid.NewGuid();
        intentRepository.GetByIdAsync(intentId, Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateIntent.Create(intentId, applicationId, "1.4.0", "1.5.0", DateTimeOffset.UnixEpoch));
        workloadInstances.ListByPluginInstanceAsync(applicationId, Arg.Any<CancellationToken>())
            .Returns([WorkloadInstance.Create(Guid.NewGuid(), applicationId, "matter-bridge", "matter-bridge", DateTimeOffset.UnixEpoch)]);
        abandonService.AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Abandon(WorkloadUpdateAbandonStatus.Abandoned, intentId, WorkloadUpdateOutcome.InProgress, false, "rolling back"));

        var result = await CreateController(Guid.NewGuid()).Abandon(intentId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await abandonService.Received(1).AbandonAsync(intentId, Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Retrying_a_roll_halt_is_refused_while_plugin_install_is_switched_off()
    {
        capabilities = DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall);

        var act = () => CreateController(Guid.NewGuid()).RetryRoll(Guid.NewGuid(), new PluginRollRetryRequest { HaltId = Guid.NewGuid() }, CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
        await rollActions.DidNotReceiveWithAnyArgs().RetryAsync(default, default, default, default);
    }

    [Fact]
    public async Task Giving_up_a_roll_is_refused_while_plugin_install_is_switched_off()
    {
        capabilities = DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall);

        var act = () => CreateController(Guid.NewGuid()).GiveUpRoll(Guid.NewGuid(), CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
        await rollActions.DidNotReceiveWithAnyArgs().GiveUpAsync(default, default, default);
    }
}
