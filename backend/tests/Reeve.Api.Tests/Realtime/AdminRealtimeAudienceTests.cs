using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Alerts;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Api.Tests.Realtime;

public sealed class AdminRealtimeAudienceTests
{
    private readonly IHubClients clients = Substitute.For<IHubClients>();
    private readonly IClientProxy proxy = Substitute.For<IClientProxy>();
    private readonly IHubContext<AdminUpdatesHub> hubContext = Substitute.For<IHubContext<AdminUpdatesHub>>();

    public AdminRealtimeAudienceTests()
    {
        clients.Group(Arg.Any<string>()).Returns(proxy);
        clients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(proxy);
        hubContext.Clients.Returns(clients);
    }

    private SignalRAlertChangeNotifier Notifier(IAlertAudience? audience = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => audience ?? Substitute.For<IAlertAudience>());
        return new SignalRAlertChangeNotifier(hubContext, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SignalRAlertChangeNotifier>.Instance);
    }

    private Task Sent(string method, int times = 1) => proxy.Received(times).SendCoreAsync(method, Arg.Any<object?[]>(), Arg.Any<CancellationToken>());

    [Fact]
    public async Task An_alert_without_a_subject_goes_to_the_group_of_its_view_permission_and_carries_only_its_id()
    {
        var id = Guid.NewGuid();

        await Notifier().NotifyAsync(new AlertChange(id, "egress.denied"));

        clients.Received(1).Group(AdminHubGroups.Permission(PermissionCodes.EgressView));
        await proxy.Received(1).SendCoreAsync(AdminUpdatesHub.AlertsChangedMethod,
            Arg.Is<object?[]>(args => args.Length == 1 && args[0] is AlertsChangedEvent && ((AlertsChangedEvent)args[0]!).AlertId == id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_about_a_device_reaches_only_the_users_who_may_see_that_device()
    {
        var id = Guid.NewGuid();
        var allowed = Guid.NewGuid();
        var withoutAccess = Guid.NewGuid();
        var audience = Substitute.For<IAlertAudience>();
        audience.UsersWhoMaySeeAsync(id, Arg.Any<CancellationToken>()).Returns([allowed]);

        await Notifier(audience).NotifyAsync(new AlertChange(id, "device.dependencies_broken"));

        clients.Received(1).Groups(Arg.Is<IReadOnlyList<string>>(groups => groups.SequenceEqual(new[] { AdminHubGroups.User(allowed) })));
        clients.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<IReadOnlyList<string>>().SelectMany(groups => groups)
            .Should().NotContain(AdminHubGroups.User(withoutAccess));
        clients.DidNotReceive().Group(AdminHubGroups.Permission(PermissionCodes.DevicesManage));
        await Sent(AdminUpdatesHub.AlertsChangedMethod);
    }

    [Fact]
    public async Task An_alert_about_a_scene_reaches_only_the_scene_user_groups_of_the_users_who_may_see_that_scene()
    {
        var id = Guid.NewGuid();
        var allowed = Guid.NewGuid();
        var audience = Substitute.For<IAlertAudience>();
        audience.UsersWhoMaySeeAsync(id, Arg.Any<CancellationToken>()).Returns([allowed]);

        await Notifier(audience).NotifyAsync(new AlertChange(id, "scene.references_missing"));

        clients.Received(1).Groups(Arg.Is<IReadOnlyList<string>>(groups => groups.SequenceEqual(new[] { AdminHubGroups.SceneUser(allowed) })));
        clients.DidNotReceive().Group(AdminHubGroups.Permission(PermissionCodes.ScenesManage));
    }

    [Fact]
    public async Task An_alert_about_an_automation_nobody_may_see_is_sent_to_nobody()
    {
        var audience = Substitute.For<IAlertAudience>();
        audience.UsersWhoMaySeeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);

        await Notifier(audience).NotifyAsync(new AlertChange(Guid.NewGuid(), "automation.disabled"));

        clients.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_transport_failure_never_reaches_the_writer_of_the_alert()
    {
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException()));

        var notify = () => Notifier().NotifyAsync(new AlertChange(Guid.NewGuid(), "egress.denied"));

        await notify.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Recovery_status_goes_to_home_manage_holders_only()
    {
        await AdminRealtime.NotifyRecoveryStatusChangedAsync(hubContext);

        clients.Received(1).Group(AdminHubGroups.Permission(PermissionCodes.HomeManage));
        clients.ReceivedCalls().Should().HaveCount(1);
        await Sent(AdminUpdatesHub.RecoveryStatusChangedMethod);
    }
}
