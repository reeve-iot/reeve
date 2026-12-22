using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterHost.Automations;

internal static class DeviceAutomationProbe
{
    private const string ClickEvent = "button.singleClick";

    public static CreateAutomationTriggerRequest OnClick(Guid device) =>
        new("DeviceEvent", $$"""{"deviceId":"{{device}}","eventType":"{{ClickEvent}}"}""");

    public static CreateAutomationTriggerRequest OnMotion(Guid camera, TimeSpan minimumInterval) =>
        new("CameraMotion", $$"""{"deviceId":"{{camera}}","cooldownSeconds":{{(int)minimumInterval.TotalSeconds}}}""");

    public static async Task<Guid> CreateWorkflowAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
            name, null, SeededWorkflow.StartOnly, null, null,
            Mode: "Parallel", MaxConcurrentRuns: 5, MaxQueuedRuns: 0, OverflowBehavior: "Drop"));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync()).Id;
    }

    public static async Task<AutomationResponse> CreateAutomationAsync(
        HttpClient client, string name, Guid workflow, params CreateAutomationTriggerRequest[] triggers)
    {
        var response = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(name, null, workflow, null, triggers));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AutomationResponse>())!;
    }

    public static Task ClickAsync(IServiceProvider host, Guid device, string eventId) =>
        PublishAsync(host, new DeviceEventSnapshot(
            device, ClickEvent, new DeviceEventPayload(ButtonIndex: 1, ClickCount: 1) { EventId = eventId }, DateTimeOffset.UtcNow));

    public static Task StartMotionAsync(IServiceProvider host, Guid camera, string stretchId) =>
        PublishAsync(host, new DeviceEventSnapshot(
            camera, DeviceEventTypeTokens.CameraMotionStarted, new DeviceEventPayload { EventId = stretchId }, DateTimeOffset.UtcNow));

    public static async Task<int> SettledRunsAsync(IReadOnlyCollection<IServiceProvider> hosts, Guid trigger, int atLeast, string because)
    {
        await Waits.UntilAsync(async () => await RunsAsync(hosts.First(), trigger) >= atLeast, because);
        foreach (var host in hosts)
        {
            await RunsEndedAsync(host);
        }

        return await RunsAsync(hosts.First(), trigger);
    }

    public static async Task StopFiringAsync(IServiceProvider host)
    {
        await ((IHostedService)host.GetRequiredService<IAutomationFires>()).StopAsync(CancellationToken.None).WaitAsync(Waits.Deferred);
        await RunsEndedAsync(host);
    }

    private static Task RunsEndedAsync(IServiceProvider host) =>
        ((IHostedService)host.GetRequiredService<IAutomationRunStarts>()).StopAsync(CancellationToken.None).WaitAsync(Waits.Deferred);

    private static Task PublishAsync(IServiceProvider host, DeviceEventSnapshot snapshot) =>
        host.GetRequiredService<InfrastructureDeviceEventFeed>().PublishAsync(snapshot, CancellationToken.None);

    private static async Task<int> RunsAsync(IServiceProvider host, Guid trigger)
    {
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().CountAsync(log => log.TriggerId == trigger);
    }
}
