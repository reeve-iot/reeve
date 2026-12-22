using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Hubs;
using Reeve.Application.Alerts;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Alerts;

[Collection("IntegrationTests")]
public sealed class AlertsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public AlertsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
        TestAuthHandler.AsPersonalAccessToken = false;
        factory.Clock.Reset();
    }

    private async Task<Guid> SignInAsAdminAsync(string name, params string[] withoutPermissions)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        TestAuthHandler.UserId = id;
        TestAuthHandler.ExcludedPermissions.Clear();
        foreach (var code in withoutPermissions) TestAuthHandler.ExcludedPermissions.Add(code);
        return id;
    }

    private async Task<Guid> SeedLiveTokenAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var id = Guid.NewGuid();
        db.PersonalAccessTokens.Add(PersonalAccessToken.Create(id, userId, "alerts-bystander", new string('f', 64), "12345678", factory.Clock.UtcNow, null));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> RaiseAsync(string kind, Dictionary<string, string?> parameters)
    {
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All[kind], parameters);
        var registry = factory.Services.GetRequiredService<IAlertRegistry>();
        await registry.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error, new AlertPayload("something is wrong", null, null, null, null), factory.Clock.UtcNow));
        await factory.Services.GetRequiredService<CoalescingAlertRegistry>().FlushAsync(CancellationToken.None);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return db.AlertRows.Where(row => row.Fingerprint == fingerprint.Hash).Select(row => row.Id).Single();
    }

    private Task<Guid> RaiseEgressAsync(string host = "example.test") =>
        RaiseAsync("egress.denied", new() { ["subsystem"] = "probe", ["host"] = host, ["port"] = "443" });

    private async Task<Guid> RaiseSecretUnreadableAsync()
    {
        var instance = await factory.CreatePluginInstanceAsync("alerts-test", "Alerts test");
        return await RaiseAsync("plugin.secret_unreadable", new() { ["pluginInstanceId"] = instance.ToString() });
    }

    private async Task<Guid> RaiseDeviceAlertAsync(Guid deviceId)
    {
        await factory.RaiseDeviceDependenciesBrokenAsync(deviceId);
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["device.dependencies_broken"], new Dictionary<string, string?> { ["deviceId"] = deviceId.ToString() });
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return db.AlertRows.Where(row => row.Fingerprint == fingerprint.Hash).Select(row => row.Id).Single();
    }

    private async Task HideDeviceAsync(Guid userId, Guid deviceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task<AlertListResponse> ListAsync(string query = "")
    {
        var response = await client.GetAsync("/api/alerts" + query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<AlertListResponse>())!;
    }

    [Fact]
    public async Task A_caller_sees_only_the_kinds_whose_view_permission_they_hold()
    {
        var egress = await RaiseEgressAsync();
        await SignInAsAdminAsync("alerts-with-egress");
        (await ListAsync()).Items.Select(alert => alert.Id).Should().Contain(egress);

        await SignInAsAdminAsync("alerts-without-egress", PermissionCodes.EgressView, PermissionCodes.IntegrationsManage);
        var list = await ListAsync();
        list.Items.Should().BeEmpty();
        (list.Total, list.AttentionCount).Should().Be((0, 0));
    }

    [Fact]
    public async Task A_caller_without_access_to_a_device_never_sees_its_alert_in_the_list_the_counts_or_a_lookup()
    {
        var device = await factory.CreateDeviceAsync("alerts/device-1", "Lamp", null, controllable: false);
        var alert = await RaiseDeviceAlertAsync(device);
        var withAccess = await SignInAsAdminAsync("alerts-device-viewer");
        (await ListAsync($"?subjectType=Device&subjectId={device}")).Items.Select(item => item.Id).Should().Equal(alert);

        var hidden = await SignInAsAdminAsync("alerts-device-hidden", PermissionCodes.IntegrationsManage);
        await HideDeviceAsync(hidden, device);
        var list = await ListAsync();
        list.Items.Should().BeEmpty();
        (list.Total, list.AttentionCount).Should().Be((0, 0));
        (await ListAsync($"?subjectType=Device&subjectId={device}")).Total.Should().Be(0);
        (await client.PostAsync($"/api/alerts/{alert}/acknowledge", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _ = withAccess;
    }

    [Fact]
    public async Task Acting_without_the_act_permission_is_refused_and_leaves_the_alert_needing_attention()
    {
        var alert = await RaiseSecretUnreadableAsync();
        await SignInAsAdminAsync("alerts-cannot-act", PermissionCodes.SecretsBind);

        (await client.PostAsync($"/api/alerts/{alert}/acknowledge", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"/api/alerts/{alert}/snooze", new AlertSnoozeRequest("1h"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"/api/alerts/{alert}/silence", new AlertSilenceRequest())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"/api/alerts/{alert}/snooze")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"/api/alerts/{alert}/silence")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var item = (await ListAsync()).Items.Single(row => row.Id == alert);
        (item.NeedsAttention, item.Acknowledged, item.CanAct).Should().Be((true, false, false));
        item.Suppressions.Should().BeEmpty();
    }

    [Fact]
    public async Task Acknowledge_snooze_silence_and_their_reversals_change_what_needs_attention()
    {
        var alert = await RaiseSecretUnreadableAsync();
        await SignInAsAdminAsync("alerts-actor");

        var acknowledged = await (await client.PostAsync($"/api/alerts/{alert}/acknowledge", null)).Content.ReadFromJsonAsync<AlertDto>();
        (acknowledged!.Acknowledged, acknowledged.NeedsAttention).Should().Be((true, false));

        var snoozed = await (await client.PostAsJsonAsync($"/api/alerts/{alert}/snooze", new AlertSnoozeRequest("1d", "away"))).Content.ReadFromJsonAsync<AlertDto>();
        snoozed!.Suppressions.Should().ContainSingle(s => s.Mode == "Snoozed");
        (await ListAsync("?needsAttention=false")).Items.Select(row => row.Id).Should().Contain(alert);

        var unsnoozed = await (await client.DeleteAsync($"/api/alerts/{alert}/snooze")).Content.ReadFromJsonAsync<AlertDto>();
        unsnoozed!.Suppressions.Should().BeEmpty();
        (await client.DeleteAsync($"/api/alerts/{alert}/snooze")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var silenced = await (await client.PostAsJsonAsync($"/api/alerts/{alert}/silence", new AlertSilenceRequest())).Content.ReadFromJsonAsync<AlertDto>();
        silenced!.Suppressed.Should().BeTrue();
        (await client.DeleteAsync($"/api/alerts/{alert}/silence")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task SignInAsync(Guid userId, DateTimeOffset at)
    {
        factory.Clock.UtcNow = at;
        using var scope = factory.Services.CreateScope();
        var user = new CurrentUserResponse(userId, "bubble-user", "Bubble", null, false, [], []);
        await scope.ServiceProvider.GetRequiredService<Reeve.Application.Authentication.ISessionStore>().CreateSessionAsync(userId, user);
    }

    [Fact]
    public async Task The_bubble_lists_what_started_after_the_previous_sign_in_and_a_dismissal_removes_it_for_that_user_only()
    {
        var start = factory.Clock.UtcNow;
        var user = await SignInAsAdminAsync("bubble-user", PermissionCodes.IntegrationsManage);
        var other = await SignInAsAdminAsync("bubble-other", PermissionCodes.IntegrationsManage);
        await RaiseEgressAsync("older.test");
        await SignInAsync(user, start.AddMinutes(1));
        await SignInAsync(other, start.AddMinutes(1));
        factory.Clock.UtcNow = start.AddMinutes(5);
        var newer = await RaiseEgressAsync("newer.test");
        await SignInAsync(user, start.AddMinutes(10));
        await SignInAsync(other, start.AddMinutes(10));

        TestAuthHandler.UserId = user;
        var bubble = await client.GetFromJsonAsync<AlertListResponse>("/api/alerts/bubble");
        bubble!.Items.Select(item => item.Id).Should().Equal(newer);
        bubble.Total.Should().Be(1);

        (await client.PostAsync($"/api/alerts/{newer}/bubble-dismiss", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync($"/api/alerts/{newer}/bubble-dismiss", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync($"/api/alerts/{Guid.NewGuid()}/bubble-dismiss", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetFromJsonAsync<AlertListResponse>("/api/alerts/bubble"))!.Items.Should().BeEmpty();
        (await ListAsync()).Items.Select(item => item.Id).Should().Contain(newer);

        TestAuthHandler.UserId = other;
        (await client.GetFromJsonAsync<AlertListResponse>("/api/alerts/bubble"))!.Items.Select(item => item.Id).Should().Equal(newer);
    }

    [Fact]
    public async Task The_bubble_never_shows_or_dismisses_an_alert_the_caller_may_not_see()
    {
        var alert = await RaiseEgressAsync();
        await SignInAsAdminAsync("bubble-without-egress", PermissionCodes.EgressView, PermissionCodes.IntegrationsManage);

        (await client.GetFromJsonAsync<AlertListResponse>("/api/alerts/bubble"))!.Items.Should().BeEmpty();
        (await client.PostAsync($"/api/alerts/{alert}/bubble-dismiss", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AlertsChanged_reaches_the_group_of_the_view_permission_and_no_other_connection()
    {
        await SignInAsAdminAsync("alerts-push-holder");
        await using var holder = await ConnectAsync();
        var bystanderUser = await SignInAsAdminAsync("alerts-push-bystander", PermissionCodes.EgressView);
        TestAuthHandler.PersonalAccessTokenId = await SeedLiveTokenAsync(bystanderUser);
        TestAuthHandler.AsPersonalAccessToken = true;
        await using var bystander = await ConnectAsync();
        TestAuthHandler.AsPersonalAccessToken = false;
        var heardByHolder = Listen(holder);
        var heardByBystander = Listen(bystander);
        await WaitUntilJoinedAsync(holder, AdminHubGroups.Permission(PermissionCodes.EgressView));

        var alert = await RaiseEgressAsync();

        (await Task.WhenAny(heardByHolder.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().Be(heardByHolder.Task);
        (await heardByHolder.Task).Should().Be(alert);
        (await Task.WhenAny(heardByBystander.Task, Task.Delay(TimeSpan.FromSeconds(2)))).Should().NotBe(heardByBystander.Task);
    }

    [Fact]
    public async Task AlertsChanged_for_a_device_is_not_pushed_to_a_user_who_may_not_see_the_device()
    {
        var device = await factory.CreateDeviceAsync("alerts/device-push", "Lamp", null, controllable: false);
        var viewer = await SignInAsAdminAsync("alerts-device-push-viewer");
        await using var viewerConnection = await ConnectAsync();
        var hidden = await SignInAsAdminAsync("alerts-device-push-hidden");
        await HideDeviceAsync(hidden, device);
        await using var hiddenConnection = await ConnectAsync();
        var heardByViewer = Listen(viewerConnection);
        var heardByHidden = Listen(hiddenConnection);
        await WaitUntilJoinedAsync(viewerConnection, AdminHubGroups.User(viewer));

        var alert = await RaiseDeviceAlertAsync(device);

        (await Task.WhenAny(heardByViewer.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().Be(heardByViewer.Task);
        (await heardByViewer.Task).Should().Be(alert);
        (await Task.WhenAny(heardByHidden.Task, Task.Delay(TimeSpan.FromSeconds(2)))).Should().NotBe(heardByHidden.Task);
    }

    private async Task<HubConnection> ConnectAsync()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/admin", options => options.UseTestServer(factory.Server))
            .Build();
        await connection.StartAsync();
        return connection;
    }

    private static TaskCompletionSource<Guid> Listen(HubConnection connection)
    {
        var heard = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<AlertsChangedEvent>(AdminUpdatesHub.AlertsChangedMethod, payload => heard.TrySetResult(payload.AlertId));
        return heard;
    }

    private async Task WaitUntilJoinedAsync(HubConnection connection, string group)
    {
        const string probe = "AlertsGroupJoinProbe";
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = connection.On(probe, () => joined.TrySetResult());
        var hub = factory.Services.GetRequiredService<IHubContext<AdminUpdatesHub>>();
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (!joined.Task.IsCompleted && DateTimeOffset.UtcNow < deadline)
        {
            await hub.Clients.Group(group).SendAsync(probe);
            await Task.WhenAny(joined.Task, Task.Delay(25));
        }

        joined.Task.IsCompleted.Should().BeTrue("a connection that never joined its group would decide the test on the join race");
    }
}
