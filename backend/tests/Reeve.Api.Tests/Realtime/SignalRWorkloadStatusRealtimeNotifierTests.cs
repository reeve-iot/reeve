using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.Tests.Realtime;

public class SignalRWorkloadStatusRealtimeNotifierTests
{
    [Fact]
    public async Task Status_change_pushes_to_the_admin_group_with_the_workload_status_method_and_payload()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        clients.Group(Arg.Any<string>()).Returns(proxy);

        var hubContext = Substitute.For<IHubContext<AdminUpdatesHub>>();
        hubContext.Clients.Returns(clients);

        var notifier = new SignalRWorkloadStatusRealtimeNotifier(hubContext);

        var pluginInstanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, "acme.zwave", "zwave-js", DateTimeOffset.UtcNow);
        instance.TransitionTo(
            WorkloadInstanceState.PendingConfiguration,
            WorkloadStateReason.ConfigRequired,
            "configuration required",
            DateTimeOffset.UtcNow);

        await notifier.NotifyStatusChangedAsync(instance);

        clients.Received(1).Group(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage));
        clients.DidNotReceive().Client(Arg.Any<string>());

        await proxy.Received(1).SendCoreAsync(
            AdminUpdatesHub.WorkloadStatusChangedMethod,
            Arg.Is<object?[]>(args =>
                args.Length == 1 &&
                args[0] is WorkloadStatusChangedEvent &&
                ((WorkloadStatusChangedEvent)args[0]!).Id == instance.Id &&
                ((WorkloadStatusChangedEvent)args[0]!).GroupInstanceId == pluginInstanceId &&
                ((WorkloadStatusChangedEvent)args[0]!).GroupId == "acme.zwave" &&
                ((WorkloadStatusChangedEvent)args[0]!).WorkloadId == "zwave-js" &&
                ((WorkloadStatusChangedEvent)args[0]!).State == "PendingConfiguration" &&
                ((WorkloadStatusChangedEvent)args[0]!).StateReason == "ConfigRequired" &&
                ((WorkloadStatusChangedEvent)args[0]!).StateMessage == "configuration required"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_running_version_behind_instance_is_pushed_with_the_stored_reason_RunningVersionBehind()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        clients.Group(Arg.Any<string>()).Returns(proxy);
        var hubContext = Substitute.For<IHubContext<AdminUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "zwave-js", DateTimeOffset.UtcNow);
        instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, DateTimeOffset.UtcNow);
        instance.TransitionTo(WorkloadInstanceState.Failed, WorkloadStateReason.RunningVersionBehind, "behind", DateTimeOffset.UtcNow);

        await new SignalRWorkloadStatusRealtimeNotifier(hubContext).NotifyStatusChangedAsync(instance);

        await proxy.Received(1).SendCoreAsync(
            AdminUpdatesHub.WorkloadStatusChangedMethod,
            Arg.Is<object?[]>(args =>
                args.Length == 1 && ((WorkloadStatusChangedEvent)args[0]!).StateReason == "RunningVersionBehind"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_throwing_send_is_swallowed_so_a_transport_hiccup_never_fails_persistence()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        clients.Group(Arg.Any<string>()).Returns(proxy);
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("hub transport down"));

        var hubContext = Substitute.For<IHubContext<AdminUpdatesHub>>();
        hubContext.Clients.Returns(clients);

        var notifier = new SignalRWorkloadStatusRealtimeNotifier(hubContext);
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "zwave-js", DateTimeOffset.UtcNow);

        var act = async () => await notifier.NotifyStatusChangedAsync(instance);

        await act.Should().NotThrowAsync("a transport failure must never surface into the persistence path");
    }
}
