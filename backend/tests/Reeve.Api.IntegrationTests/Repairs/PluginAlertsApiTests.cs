using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Hubs;
using Reeve.Application.Alerts;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.Repairs;
using PluginSeverity = Reeve.PluginAbstractions.Repairs.IssueSeverity;

namespace Reeve.Api.IntegrationTests.Repairs;

[Collection("IntegrationTests")]
public sealed class PluginAlertsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public PluginAlertsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    private async Task SignInAsAdminAsync(string name)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    private async Task<(Guid InstanceId, PluginIssueRegistry Registry)> SeedStubInstanceAndRegistryAsync()
    {
        var instanceId = await factory.CreateStoppedPluginInstanceAsync(StubRepairsPluginFactory.PluginTypeIdValue, "Stub Repairs Instance");
        return (instanceId, BuildRegistry(instanceId));
    }

    private PluginIssueRegistry BuildRegistry(Guid instanceId) => new(
        instanceId,
        factory.Services.GetRequiredService<IServiceScopeFactory>(),
        factory.Services.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>(),
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    private async Task<AlertListResponse> ListPluginAlertsAsync()
    {
        var response = await client.GetAsync("/api/alerts?box=PluginsAndWorkloads");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<AlertListResponse>())!;
    }

    private async Task<Guid> AlertIdAsync(Guid instanceId, string code)
    {
        using var scope = factory.Services.CreateScope();
        var lookup = scope.ServiceProvider.GetRequiredService<IAlertLookup>();
        return (await lookup.FindAsync(PluginIssueAlerts.FingerprintOf(instanceId, code).Hash))!.Id;
    }

    private const string AdminGroupJoinProbe = "AdminGroupJoinProbe";

    private async Task WaitUntilJoinedToTheAdminGroupAsync(HubConnection connection)
    {
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = connection.On(AdminGroupJoinProbe, () => joined.TrySetResult());
        var hub = factory.Services.GetRequiredService<IHubContext<AdminUpdatesHub>>();

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (!joined.Task.IsCompleted && DateTimeOffset.UtcNow < deadline)
        {
            await hub.Clients.Group(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage)).SendAsync(AdminGroupJoinProbe);
            await Task.WhenAny(joined.Task, Task.Delay(25));
        }

        joined.Task.IsCompleted.Should().BeTrue("a connection that never joined the group would decide the test on the join race");
    }

    [Fact]
    public async Task A_raised_plugin_issue_is_listed_as_a_plugin_alert_and_clearing_resolves_it()
    {
        await SignInAsAdminAsync("plugin-alerts-cycle");
        var (_, registry) = await SeedStubInstanceAndRegistryAsync();

        await registry.RaiseIssueAsync("cycle", PluginSeverity.Warning, "warn");
        await registry.RaiseIssueAsync("cycle", PluginSeverity.Error, "warn-updated");

        var listed = (await ListPluginAlertsAsync()).Items.Should().ContainSingle().Subject;
        listed.Kind.Should().Be("plugin.issue");
        listed.Message.Should().Be("warn-updated");
        listed.Active.Should().BeTrue();

        await registry.ClearIssueAsync("cycle");

        (await ListPluginAlertsAsync()).Items.Should().NotContain(a => a.Active);
    }

    [Fact]
    public async Task A_silence_set_on_a_plugin_alert_outlives_a_clear_and_a_re_raise()
    {
        await SignInAsAdminAsync("plugin-alerts-silence");
        var (instanceId, registry) = await SeedStubInstanceAndRegistryAsync();
        await registry.RaiseIssueAsync("noisy", PluginSeverity.Error, "first");
        var alertId = await AlertIdAsync(instanceId, "noisy");
        (await client.PostAsJsonAsync($"/api/alerts/{alertId}/silence", new AlertSilenceRequest())).StatusCode.Should().Be(HttpStatusCode.OK);

        await registry.ClearIssueAsync("noisy");
        await registry.RaiseIssueAsync("noisy", PluginSeverity.Error, "again");

        var again = (await ListPluginAlertsAsync()).Items.Single(a => a.Active);
        again.Suppressed.Should().BeTrue("a silence belongs to the fingerprint, not to one occurrence");
    }

    [Fact]
    public async Task Two_registries_raising_the_same_code_produce_one_alert()
    {
        await SignInAsAdminAsync("plugin-alerts-dedup");
        var instanceId = await factory.CreateStoppedPluginInstanceAsync(StubRepairsPluginFactory.PluginTypeIdValue, "Dedup");

        await BuildRegistry(instanceId).RaiseIssueAsync("dedup-code", PluginSeverity.Warning, "first");
        await BuildRegistry(instanceId).RaiseIssueAsync("dedup-code", PluginSeverity.Critical, "second");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var fingerprint = PluginIssueAlerts.FingerprintOf(instanceId, "dedup-code").Hash;
        var rows = await db.AlertRows.Where(a => a.Fingerprint == fingerprint).ToListAsync();
        rows.Should().ContainSingle().Which.Message.Should().Be("second");
    }

    [Fact]
    public async Task A_repair_flow_started_from_the_alert_clears_it_and_writes_the_completed_audit()
    {
        await SignInAsAdminAsync("plugin-alerts-flow");
        var (instanceId, registry) = await SeedStubInstanceAndRegistryAsync();
        await registry.RaiseIssueAsync(
            StubRepairsPluginFactory.CodeValue, PluginSeverity.Error, "Repair me.", repairFlowId: StubRepairsPluginFactory.FlowIdValue);
        var alertId = await AlertIdAsync(instanceId, StubRepairsPluginFactory.CodeValue);

        var startResp = await client.PostAsync($"/api/alerts/{alertId}/repair/start", content: null);
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = (await startResp.Content.ReadFromJsonAsync<RepairFlowStartResponse>())!;

        var submit = await client.PostAsJsonAsync(
            $"/api/alerts/{alertId}/repair/{start.FlowId}/submit",
            new { stepId = start.Step.Id, answers = new Dictionary<string, object?>() });
        submit.StatusCode.Should().Be(HttpStatusCode.OK);
        (await submit.Content.ReadFromJsonAsync<RepairFlowSubmitResponse>())!.Done.Should().BeTrue();

        (await ListPluginAlertsAsync()).Items.Should().NotContain(a => a.Active);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.Select(a => a.EventType).ToListAsync()).Should().Contain("repairs.flow.completed");
    }

    [Fact]
    public async Task A_member_without_integrations_manage_cannot_see_or_repair_a_plugin_alert()
    {
        var (instanceId, registry) = await SeedStubInstanceAndRegistryAsync();
        await registry.RaiseIssueAsync("hidden", PluginSeverity.Error, "x", repairFlowId: StubRepairsPluginFactory.FlowIdValue);
        var alertId = await AlertIdAsync(instanceId, "hidden");

        TestAuthHandler.UserId = await factory.CreateUserAsync("plugin-alerts-member", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);

        (await client.PostAsync($"/api/alerts/{alertId}/repair/start", content: null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListPluginAlertsAsync()).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_who_may_see_but_not_act_on_an_alert_is_refused_the_repair()
    {
        await SignInAsAdminAsync("plugin-alerts-viewer");
        var instanceId = await factory.CreateStoppedPluginInstanceAsync(StubRepairsPluginFactory.PluginTypeIdValue, "Viewer");
        await BuildRegistry(instanceId).RaiseIssueAsync(
            "secret_unreadable", PluginSeverity.Error, "x", repairFlowId: StubRepairsPluginFactory.FlowIdValue);
        var alertId = await AlertIdAsync(instanceId, "secret_unreadable");
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.SecretsBind);

        (await client.PostAsync($"/api/alerts/{alertId}/repair/start", content: null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Repairing_an_unknown_alert_is_not_found_and_an_anonymous_caller_is_unauthorised()
    {
        await SignInAsAdminAsync("plugin-alerts-unknown");
        (await client.PostAsync($"/api/alerts/{Guid.NewGuid()}/repair/start", content: null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        TestAuthHandler.UserId = Guid.Empty;
        (await client.PostAsync($"/api/alerts/{Guid.NewGuid()}/repair/start", content: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Raising_a_plugin_issue_pushes_AlertsChanged_to_the_admin_group()
    {
        await SignInAsAdminAsync("plugin-alerts-push");
        var (instanceId, registry) = await SeedStubInstanceAndRegistryAsync();

        var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/admin", o => { o.UseTestServer(factory.Server); })
            .Build();
        var received = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<AlertsChangedEvent>(AdminUpdatesHub.AlertsChangedMethod, payload => received.TrySetResult(payload.AlertId));
        await connection.StartAsync();
        try
        {
            await WaitUntilJoinedToTheAdminGroupAsync(connection);
            await registry.RaiseIssueAsync("push-test", PluginSeverity.Critical, "boom");
            var completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            completed.Should().Be(received.Task);
            (await received.Task).Should().Be(await AlertIdAsync(instanceId, "push-test"));
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }
}
