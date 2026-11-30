using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Core.Relocate;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadRelocateControllerTests
{
    private readonly IWorkloadRelocateService relocateService = Substitute.For<IWorkloadRelocateService>();

    private Reeve.Application.Configuration.IDeploymentCapabilities capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All;

    private WorkloadRelocateController CreateController() =>
        new(relocateService, NullLogger<WorkloadRelocateController>.Instance, capabilities);

    private static RelocatePlan NodeBoundPlan(Guid instanceId) => new()
    {
        InstanceId = instanceId,
        NewNodeSelector = new Dictionary<string, string> { ["kubernetes.io/hostname"] = "node-b" },
        NodeBoundVolumes = new[]
        {
            new NodeBoundVolume
            {
                VolumeId = "state",
                Criticality = VolumeCriticality.Critical,
                Description = "Thread dataset — bonded devices lost if deleted.",
                PvcName = "reeve-wl-acme-thread-border-router-state-abcd1234",
                BoundNode = "node-a",
            },
        },
    };

    private static RelocateExecuteRequest ExecuteRequest() => new()
    {
        NodeSelector = new Dictionary<string, string> { ["kubernetes.io/hostname"] = "node-b" },
    };

    [Fact]
    public async Task Execute_is_refused_before_the_service_is_called_while_workload_operations_is_switched_off()
    {
        capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(
            Reeve.Application.Configuration.CapabilitySwitches.WorkloadOperations);

        var act = () => CreateController().Execute(Guid.NewGuid(), ExecuteRequest(), CancellationToken.None);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("workload-operations");
        await relocateService.DidNotReceiveWithAnyArgs().ExecuteRelocateAsync(default, default!, default);
    }

    [Fact]
    public async Task Plan_stays_open_while_workload_operations_is_switched_off()
    {
        capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(
            Reeve.Application.Configuration.CapabilitySwitches.WorkloadOperations);
        var id = Guid.NewGuid();
        relocateService.PlanRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(NodeBoundPlan(id));

        var result = await CreateController().Plan(id, new RelocateRequest { NodeSelector = ExecuteRequest().NodeSelector }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public void Controller_is_gated_on_the_workloads_approve_policy()
    {
        var policies = typeof(WorkloadRelocateController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();

        policies.Should().ContainSingle().Which.Should().Be(PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public void No_action_relaxes_the_gate_with_allow_anonymous_or_a_weaker_policy()
    {
        var actions = typeof(WorkloadRelocateController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        actions.SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false)).Should().BeEmpty();

        actions
            .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false))
            .Select(a => a.Policy)
            .Where(p => p is not null && p != PermissionCodes.WorkloadsApprove)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Plan_projects_a_node_bound_volume_to_the_wire()
    {
        var id = Guid.NewGuid();
        relocateService
            .PlanRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(NodeBoundPlan(id));

        var result = await CreateController().Plan(
            id,
            new RelocateRequest { NodeSelector = new Dictionary<string, string> { ["kubernetes.io/hostname"] = "node-b" } },
            CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RelocatePlanResponse>().Subject;
        body.NodeBoundVolumes.Should().ContainSingle().Which.Should().BeEquivalentTo(new NodeBoundVolumeResponse
        {
            VolumeId = "state",
            Criticality = "Critical",
            Description = "Thread dataset — bonded devices lost if deleted.",
            PvcName = "reeve-wl-acme-thread-border-router-state-abcd1234",
            BoundNode = "node-a",
        });
    }

    [Fact]
    public async Task Plan_lists_the_volumes_whose_node_binding_could_not_be_verified()
    {
        var id = Guid.NewGuid();
        relocateService
            .PlanRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(NodeBoundPlan(id) with
            {
                UnverifiedVolumes =
                [
                    new UnverifiedVolume
                    {
                        VolumeId = "data",
                        Criticality = VolumeCriticality.Recoverable,
                        Description = "Recorded history.",
                        PvcName = "reeve-wl-acme-thread-border-router-data-abcd1234",
                    },
                ],
            });

        var result = await CreateController().Plan(
            id,
            new RelocateRequest { NodeSelector = new Dictionary<string, string> { ["kubernetes.io/hostname"] = "node-b" } },
            CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RelocatePlanResponse>().Subject;
        body.UnverifiedVolumes.Should().ContainSingle().Which.Should().BeEquivalentTo(new UnverifiedVolumeResponse
        {
            VolumeId = "data",
            Criticality = "Recoverable",
            Description = "Recorded history.",
            PvcName = "reeve-wl-acme-thread-border-router-data-abcd1234",
        });
    }

    [Fact]
    public async Task Plan_returns_404_for_an_unknown_instance()
    {
        relocateService
            .PlanRelocateAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns((RelocatePlan?)null);

        var result = await CreateController().Plan(Guid.NewGuid(), new RelocateRequest(), CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Execute_with_a_node_bound_volume_returns_200_without_confirmation_and_names_the_volume()
    {
        var id = Guid.NewGuid();
        relocateService
            .ExecuteRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.Relocated(NodeBoundPlan(id)));

        var result = await CreateController().Execute(id, ExecuteRequest(), CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RelocateExecuteResponse>().Subject;
        body.RedeployTriggered.Should().BeTrue();
        body.NodeBoundVolumes.Should().ContainSingle().Which.BoundNode.Should().Be("node-a");
    }

    [Fact]
    public async Task Execute_returns_409_when_the_instance_is_not_mutable()
    {
        relocateService
            .ExecuteRelocateAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.NotMutable());

        var result = await CreateController().Execute(Guid.NewGuid(), new RelocateExecuteRequest(), CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>();
    }

    [Fact]
    public async Task Execute_returns_422_with_the_reason_when_the_host_refused_the_workload()
    {
        relocateService
            .ExecuteRelocateAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.HostRefused("The manual externalGatewayUrl is cluster-internal."));

        var result = await CreateController().Execute(Guid.NewGuid(), new RelocateExecuteRequest(), CancellationToken.None);

        result.Should().BeOfType<UnprocessableEntityObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be("The manual externalGatewayUrl is cluster-internal.");
    }

    [Fact]
    public async Task Execute_NotMutable_409_carries_the_NotMutable_errorCode()
    {
        relocateService
            .ExecuteRelocateAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.NotMutable());

        var result = await CreateController().Execute(Guid.NewGuid(), new RelocateExecuteRequest(), CancellationToken.None);

        var problem = result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions.Should().ContainKey("errorCode")
            .WhoseValue.Should().Be("NotMutable");
    }

    [Fact]
    public async Task Execute_SelectorNotRepresentable_409_carries_the_SelectorNotRepresentable_errorCode()
    {
        var id = Guid.NewGuid();
        var plan = NodeBoundPlan(id) with { SelectorRepresentable = false };
        relocateService
            .ExecuteRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.SelectorNotRepresentable(plan));

        var result = await CreateController().Execute(id, ExecuteRequest(), CancellationToken.None);

        var problem = result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions.Should().ContainKey("errorCode")
            .WhoseValue.Should().Be("SelectorNotRepresentable");
    }

    [Fact]
    public async Task Execute_AdoptedClaimNotRelocatable_409_carries_the_AdoptedClaimNotRelocatable_errorCode()
    {
        var id = Guid.NewGuid();
        var plan = NodeBoundPlan(id) with { AdoptedVolumesBlockingRelocate = NodeBoundPlan(id).NodeBoundVolumes };
        relocateService
            .ExecuteRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.AdoptedClaimNotRelocatable(plan));

        var result = await CreateController().Execute(id, ExecuteRequest(), CancellationToken.None);

        var problem = result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions.Should().ContainKey("errorCode")
            .WhoseValue.Should().Be("AdoptedClaimNotRelocatable");
    }

    [Fact]
    public async Task Execute_on_a_provider_that_cannot_relocate_is_409_with_its_errorCode()
    {
        relocateService
            .ExecuteRelocateAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.NotSupportedByProvider());

        var result = await CreateController().Execute(Guid.NewGuid(), ExecuteRequest(), CancellationToken.None);

        var problem = result.Should().BeOfType<ConflictObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions.Should().ContainKey("errorCode")
            .WhoseValue.Should().Be("RelocateIsKubernetesOnly");
    }

    [Fact]
    public async Task Execute_returns_404_for_an_unknown_instance()
    {
        relocateService
            .ExecuteRelocateAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(RelocateResult.NotFound());

        var result = await CreateController().Execute(Guid.NewGuid(), new RelocateExecuteRequest(), CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    private static Dictionary<string, string> QuotedSelector() =>
        new() { ["intel.feature.node.kubernetes.io/gpu"] = "'true'" };

    [Fact]
    public async Task Plan_with_an_illegal_label_value_is_400_and_never_reaches_the_service()
    {
        var result = await CreateController().Plan(
            Guid.NewGuid(), new RelocateRequest { NodeSelector = QuotedSelector() }, CancellationToken.None);

        var problem = result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions.Should().ContainKey("errorCode").WhoseValue.Should().Be("InvalidNodeSelector");
        problem.Detail.Should().Contain("'true'", "the operator must see which value was refused");

        await relocateService.DidNotReceiveWithAnyArgs()
            .PlanRelocateAsync(default, default!, default);
    }

    [Fact]
    public async Task Execute_with_an_illegal_label_value_is_400_and_nothing_is_mutated()
    {
        var result = await CreateController().Execute(
            Guid.NewGuid(),
            new RelocateExecuteRequest { NodeSelector = QuotedSelector() },
            CancellationToken.None);

        var problem = result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions.Should().ContainKey("errorCode").WhoseValue.Should().Be("InvalidNodeSelector");

        await relocateService.DidNotReceiveWithAnyArgs()
            .ExecuteRelocateAsync(default, default!, default);
    }

    [Fact]
    public async Task An_illegal_label_KEY_is_refused_too()
    {
        var result = await CreateController().Plan(
            Guid.NewGuid(),
            new RelocateRequest { NodeSelector = new Dictionary<string, string> { ["UPPER/gpu"] = "true" } },
            CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions.Should().ContainKey("errorCode").WhoseValue.Should().Be("InvalidNodeSelector");
    }

    [Fact]
    public async Task A_legal_selector_still_reaches_the_service()
    {
        var id = Guid.NewGuid();
        relocateService
            .PlanRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(NodeBoundPlan(id));

        var result = await CreateController().Plan(
            id,
            new RelocateRequest
            {
                NodeSelector = new Dictionary<string, string> { ["intel.feature.node.kubernetes.io/gpu"] = "true" },
            },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task An_empty_selector_still_reaches_the_service_because_it_removes_the_pin()
    {
        var id = Guid.NewGuid();
        relocateService
            .PlanRelocateAsync(id, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(NodeBoundPlan(id));

        var result = await CreateController().Plan(id, new RelocateRequest(), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }
}
