using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginDeployment;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadRetainedVolumesControllerTests
{
    private readonly IRetainedVolumeService retainedVolumeService = Substitute.For<IRetainedVolumeService>();

    private readonly IWorkloadProviderRegistry providerRegistry = Substitute.For<IWorkloadProviderRegistry>();

    private Reeve.Application.Configuration.IDeploymentCapabilities capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All;

    private WorkloadRetainedVolumesController CreateController()
    {
        providerRegistry.Describe(Arg.Any<WorkloadProviderId>())
            .Returns(call => ShippedWorkloadProviders.Describe(call.Arg<WorkloadProviderId>()));
        return new(retainedVolumeService, providerRegistry, capabilities);
    }

    [Fact]
    public async Task Purge_is_refused_before_the_service_is_called_while_workload_operations_is_switched_off()
    {
        capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(
            Reeve.Application.Configuration.CapabilitySwitches.WorkloadOperations);

        var act = () => CreateController().Purge(Guid.NewGuid(), CancellationToken.None);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("workload-operations");
        await retainedVolumeService.DidNotReceiveWithAnyArgs().TryPurgeAsync(default, default, default);
    }

    [Fact]
    public async Task Purge_reaches_the_service_while_workload_operations_is_on()
    {
        var id = Guid.NewGuid();
        retainedVolumeService.TryPurgeAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(RetainedVolumePurgeResult.Purged(DateTimeOffset.UnixEpoch));

        var result = await CreateController().Purge(id, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Marking_a_volume_handled_is_refused_before_the_service_is_called_while_workload_operations_is_switched_off()
    {
        capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(
            Reeve.Application.Configuration.CapabilitySwitches.WorkloadOperations);

        var act = () => CreateController().Reattach(Guid.NewGuid(), CancellationToken.None);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("workload-operations");
        await retainedVolumeService.DidNotReceiveWithAnyArgs().TryMarkReattachedAsync(default, default, default);
    }

    [Fact]
    public async Task Marking_a_volume_handled_reaches_the_service_while_workload_operations_is_on()
    {
        var id = Guid.NewGuid();
        retainedVolumeService.TryMarkReattachedAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateController().Reattach(id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
    }

    private static readonly DateTimeOffset Now = new(2026, 7, 7, 12, 0, 0, TimeSpan.Zero);

    private static RetainedVolume RetainedZwaveState()
        => RetainedVolume.Record(
            Guid.NewGuid(),
            "zwave",
            "zwave-js",
            "state",
            "reeve-wl-zwave-zwave-js-state-abcd1234",
            "1Gi",
            VolumeCriticality.Critical,
            "Z-Wave network keys — bonded devices lost if deleted.",
            KubernetesProvider.Id,
            RetainedVolumeSchemeId.Kubernetes,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Now);

    [Fact]
    public void Controller_is_gated_on_the_integrations_manage_policy()
    {
        var policies = typeof(WorkloadRetainedVolumesController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();

        policies.Should().ContainSingle().Which.Should().Be(PermissionCodes.IntegrationsManage);
    }

    [Fact]
    public void No_action_relaxes_the_gate_with_allow_anonymous_or_a_weaker_policy()
    {
        var actions = typeof(WorkloadRetainedVolumesController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        actions.SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false)).Should().BeEmpty();

        var allowedActionPolicies = new[] { PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove };
        actions
            .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false))
            .Select(a => a.Policy)
            .Where(p => p is not null && !allowedActionPolicies.Contains(p))
            .Should().BeEmpty();
    }

    [Fact]
    public void Purge_is_gated_on_the_elevated_workloads_approve_policy()
    {
        var purge = typeof(WorkloadRetainedVolumesController)
            .GetMethod(nameof(WorkloadRetainedVolumesController.Purge));

        purge.Should().NotBeNull();
        purge!.GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .Should().ContainSingle().Which.Should().Be(PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public void Reattach_rides_the_class_level_integrations_manage_gate_only()
    {
        var reattach = typeof(WorkloadRetainedVolumesController)
            .GetMethod(nameof(WorkloadRetainedVolumesController.Reattach));

        reattach.Should().NotBeNull();
        reattach!.GetCustomAttributes<AuthorizeAttribute>(inherit: false).Should().BeEmpty(
            "reattach adds no method-level policy — it rides the class-level IntegrationsManage gate");
    }

    [Fact]
    public async Task List_returns_200_and_the_matching_retained_volumes_with_the_criticality_description()
    {
        var record = RetainedZwaveState();
        retainedVolumeService
            .ListOfferableByPluginTypeAsync("zwave", Arg.Any<CancellationToken>())
            .Returns(new[] { record });

        var result = await CreateController().List("zwave", CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RetainedVolumeListResponse>().Subject;
        var item = body.Items.Should().ContainSingle().Subject;
        item.Id.Should().Be(record.Id);
        item.VolumeId.Should().Be("state");
        item.GroupId.Should().Be("zwave");
        item.WorkloadId.Should().Be("zwave-js");
        item.ResourceName.Should().Be("reeve-wl-zwave-zwave-js-state-abcd1234");
        item.Criticality.Should().Be("Critical");
        item.CriticalityDescription.Should().Be("Z-Wave network keys — bonded devices lost if deleted.");
        item.Size.Should().Be("1Gi");
        item.Provider.Should().Be("Kubernetes");
        item.SourceWorkloadInstanceId.Should().Be(record.SourceWorkloadInstanceId);
        item.RetainedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task List_passes_the_query_plugin_type_through_to_the_service()
    {
        retainedVolumeService
            .ListOfferableByPluginTypeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RetainedVolume>());

        await CreateController().List("zigbee", CancellationToken.None);

        await retainedVolumeService.Received(1).ListOfferableByPluginTypeAsync("zigbee", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_returns_200_with_an_empty_list_when_no_retained_data_matches()
    {
        retainedVolumeService
            .ListOfferableByPluginTypeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RetainedVolume>());

        var result = await CreateController().List("zwave", CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RetainedVolumeListResponse>().Subject;
        body.Items.Should().BeEmpty("the wizard skips the restore step when no prior data matches");
    }

    [Fact]
    public async Task List_with_no_plugin_type_returns_ALL_active_retained_volumes_for_the_panel()
    {
        var record = RetainedZwaveState();
        retainedVolumeService.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { record });

        var result = await CreateController().List(null, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RetainedVolumeListResponse>().Subject;
        body.Items.Should().ContainSingle().Which.Id.Should().Be(record.Id);
        await retainedVolumeService.DidNotReceive().ListOfferableByPluginTypeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await retainedVolumeService.Received(1).ListActiveAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_with_a_blank_plugin_type_query_still_lists_ALL_active_volumes()
    {
        var record = RetainedZwaveState();
        retainedVolumeService.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { record });

        var result = await CreateController().List("   ", CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RetainedVolumeListResponse>().Subject;
        body.Items.Should().ContainSingle();
        await retainedVolumeService.Received(1).ListActiveAsync(Arg.Any<CancellationToken>());
        await retainedVolumeService.DidNotReceive().ListOfferableByPluginTypeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Purge_frees_the_volume_and_returns_the_purged_timestamp()
    {
        var id = Guid.NewGuid();
        retainedVolumeService
            .TryPurgeAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(RetainedVolumePurgeResult.Purged(Now));

        var result = await CreateController().Purge(id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<RetainedVolumePurgeResponse>().Subject;
        body.Id.Should().Be(id);
        body.PurgedAtUtc.Should().Be(Now);
        await retainedVolumeService.Received(1).TryPurgeAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Purge_returns_404_when_the_row_is_unknown_or_already_purged()
    {
        var id = Guid.NewGuid();
        retainedVolumeService
            .TryPurgeAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(RetainedVolumePurgeResult.NotFound());

        var result = await CreateController().Purge(id, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Purge_returns_409_when_the_volume_is_claimed_by_an_in_flight_restore()
    {
        var id = Guid.NewGuid();
        retainedVolumeService
            .TryPurgeAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(RetainedVolumePurgeResult.Claimed());

        var result = await CreateController().Purge(id, CancellationToken.None);

        result.Result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task Purge_returns_409_naming_the_real_causes_when_the_delete_is_refused()
    {
        var id = Guid.NewGuid();
        retainedVolumeService
            .TryPurgeAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(RetainedVolumePurgeResult.DeleteFailed());

        var result = await CreateController().Purge(id, CancellationToken.None);

        var conflict = result.Result.Should().BeOfType<ConflictObjectResult>().Subject;
        var detail = conflict.Value.Should().BeAssignableTo<ProblemDetails>().Subject.Detail;
        detail.Should().Contain("unreachable").And.Contain("still uses the volume").And.Contain("naming scheme")
            .And.NotContain("switched away");
    }

    [Fact]
    public async Task Reattach_marks_the_row_handled_and_returns_ok()
    {
        var id = Guid.NewGuid();
        retainedVolumeService
            .TryMarkReattachedAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await CreateController().Reattach(id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await retainedVolumeService.Received(1).TryMarkReattachedAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reattach_returns_404_when_the_row_is_unknown_or_already_inactive()
    {
        var id = Guid.NewGuid();
        retainedVolumeService
            .TryMarkReattachedAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await CreateController().Reattach(id, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task List_treats_a_present_plugin_type_query_as_the_wizard_offerable_by_type_path()
    {
        retainedVolumeService
            .ListOfferableByPluginTypeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RetainedVolume>());

        await CreateController().List("zwave", CancellationToken.None);

        await retainedVolumeService.Received(1).ListOfferableByPluginTypeAsync("zwave", Arg.Any<CancellationToken>());
        await retainedVolumeService.DidNotReceive().ListActiveAsync(Arg.Any<CancellationToken>());
    }
}
