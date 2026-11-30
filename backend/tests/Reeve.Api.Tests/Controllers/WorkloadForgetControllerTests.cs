using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Core;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadForgetControllerTests
{
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadLifecycleService lifecycle = Substitute.For<IWorkloadLifecycleService>();
    private readonly IActiveWorkloadIntentProvider intentProvider = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IWorkloadClock clock = Substitute.For<IWorkloadClock>();
    private readonly IDeploymentCapabilities capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All;

    public WorkloadForgetControllerTests() => clock.UtcNow.Returns(Now);

    private WorkloadForgetController Create()
    {
        var controller = new WorkloadForgetController(
            repository, lifecycle, intentProvider, clock,
            Options.Create(new WorkloadRepairsOptions()), capabilities);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Actor.ToString())], "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };
        return controller;
    }

    private static WorkloadForgetLeftBehind LeftBehind(Guid id, string? revokeError = null) => new()
    {
        InstanceId = id,
        GroupInstanceId = Guid.NewGuid(),
        GroupId = "bridge",
        WorkloadId = "main",
        Provider = null,
        Retention = WorkloadRetention.RetainAll,
        TerminatingSinceUtc = Now.AddHours(-1),
        LastTeardownMessage = "the daemon is gone",
        Volumes = [new RetainedVolumeSnapshotItem
        {
            VolumeId = "state", ResourceName = "reeve-bridge-state", Size = "1Gi", Criticality = VolumeCriticality.Recoverable,
        }],
        RestoreClaims = ["reeve-bridge-old"],
        CredentialRevokeError = revokeError,
    };

    [Fact]
    public async Task Forget_answers_what_is_left_behind_and_passes_the_actor_to_the_library()
    {
        var id = Guid.NewGuid();
        lifecycle.ForgetAsync(id, Actor, Arg.Any<CancellationToken>()).Returns(
            new WorkloadForgetResult { Outcome = WorkloadForgetOutcome.Forgotten, LeftBehind = LeftBehind(id) });

        var result = await Create().Forget(id, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WorkloadForgetResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(id);
        body.Volumes.Should().ContainSingle().Which.ResourceName.Should().Be("reeve-bridge-state");
        body.RestoreClaims.Should().Equal("reeve-bridge-old");
        body.CredentialRevokeError.Should().BeNull();
        body.Retention.Should().Be(nameof(WorkloadRetention.RetainAll));
    }

    [Fact]
    public async Task Forget_reports_the_librarys_revoke_error_as_it_is()
    {
        var id = Guid.NewGuid();
        lifecycle.ForgetAsync(id, Actor, Arg.Any<CancellationToken>()).Returns(
            new WorkloadForgetResult { Outcome = WorkloadForgetOutcome.Forgotten, LeftBehind = LeftBehind(id, "store down") });

        var result = await Create().Forget(id, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WorkloadForgetResponse>()
            .Which.CredentialRevokeError.Should().Be("store down");
    }

    [Fact]
    public async Task Forget_answers_404_for_an_unknown_workload()
    {
        var id = Guid.NewGuid();
        lifecycle.ForgetAsync(id, Actor, Arg.Any<CancellationToken>())
            .Returns(new WorkloadForgetResult { Outcome = WorkloadForgetOutcome.NotFound });

        (await Create().Forget(id, CancellationToken.None)).Should().BeOfType<NotFoundObjectResult>();
    }

    [Theory]
    [InlineData(WorkloadForgetOutcome.NotTearingDown)]
    [InlineData(WorkloadForgetOutcome.TeardownNotStuck)]
    [InlineData(WorkloadForgetOutcome.UpdateInProgress)]
    public async Task Forget_answers_409_with_a_message_for_every_other_refusal(WorkloadForgetOutcome outcome)
    {
        var id = Guid.NewGuid();
        lifecycle.ForgetAsync(id, Actor, Arg.Any<CancellationToken>()).Returns(new WorkloadForgetResult
        {
            Outcome = outcome,
            BlockingState = WorkloadInstanceState.Healthy,
            EligibleAtUtc = Now.AddMinutes(5),
            ActiveIntentId = Guid.NewGuid(),
        });

        var result = await Create().Forget(id, CancellationToken.None);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Availability_is_offered_only_to_a_row_terminating_for_longer_than_the_stuck_threshold()
    {
        var stuck = TerminatingSince(Now.AddHours(-1));
        var fresh = TerminatingSince(Now.AddMinutes(-1));
        var healthy = Instance(WorkloadInstanceState.Healthy, Now.AddHours(-1));

        (await Availability(stuck)).Available.Should().BeTrue();
        var young = await Availability(fresh);
        young.Available.Should().BeFalse();
        young.EligibleAtUtc.Should().Be(fresh.LastTransitionAtUtc + TimeSpan.FromMinutes(15));
        (await Availability(healthy)).Available.Should().BeFalse();
    }

    [Fact]
    public async Task Availability_is_withheld_with_a_reason_while_an_update_is_open()
    {
        var stuck = TerminatingSince(Now.AddHours(-1));
        intentProvider.GetActiveIntentIdAsync(stuck.GroupInstanceId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var response = await Availability(stuck);

        response.Available.Should().BeFalse();
        response.Reason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Availability_answers_404_for_an_unknown_workload()
    {
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        (await Create().GetAvailability(Guid.NewGuid(), CancellationToken.None)).Result.Should().BeOfType<NotFoundObjectResult>();
    }

    private async Task<WorkloadForgetAvailabilityResponse> Availability(WorkloadInstance instance)
    {
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var result = await Create().GetAvailability(instance.Id, CancellationToken.None);
        return result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WorkloadForgetAvailabilityResponse>().Subject;
    }

    private static WorkloadInstance TerminatingSince(DateTimeOffset since) => Instance(WorkloadInstanceState.Terminating, since);

    private static WorkloadInstance Instance(WorkloadInstanceState state, DateTimeOffset since)
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.bridge", "main", since);
        instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, since);
        if (state == WorkloadInstanceState.Healthy)
        {
            instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, since);
        }
        else if (state == WorkloadInstanceState.Terminating)
        {
            instance.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, since);
        }

        return instance;
    }
}
