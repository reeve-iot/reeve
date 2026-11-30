using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterHost.Automations;

[Collection("TriggerHostPlacement")]
public sealed class AutomationReconcilerReplicaTests(TriggerHostPlacementFactory factory)
{
    [Fact]
    public async Task An_automation_created_on_one_replica_is_armed_on_another_with_no_hint()
    {
        await using var world = await StartAsync();

        var created = await world.CreateAutomationAsync();

        var triggerId = created.Triggers.Single().Id;
        await world.ObservedTriggers.WaitUntilAsync(
            armed => armed.Any(trigger => trigger.TriggerId == triggerId && trigger.IsRunning),
            "the deaf replica arms the trigger the other replica created");
    }

    [Fact]
    public async Task An_automation_disabled_on_one_replica_is_disarmed_on_another_with_no_hint()
    {
        await using var world = await StartAsync();
        var created = await world.CreateAutomationAsync();
        var triggerId = created.Triggers.Single().Id;
        await world.ObservedTriggers.WaitUntilAsync(
            armed => armed.Any(trigger => trigger.TriggerId == triggerId && trigger.IsRunning),
            "the deaf replica arms the trigger before it is disabled");

        var response = await world.Writer.Client.PutAsJsonAsync(
            $"api/automations/{created.Id}/enabled", new SetEnabledRequest(false));
        response.EnsureSuccessStatusCode();

        await world.ObservedTriggers.WaitUntilAsync(
            armed => armed.Where(trigger => trigger.TriggerId == triggerId).All(trigger => !trigger.IsRunning),
            "the deaf replica disarms the trigger of the automation the other replica disabled");
    }

    private async Task<World> StartAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var first = await FencedReplica.StartServingAsync(factory);
        var second = await FencedReplica.StartServingAsync(factory);
        FencedReplica[] replicas = [first, second];
        IServiceProvider[] hosts = [factory.Services, first.Services, second.Services];

        var holder = await UnitKinds.WaitForHolderAsync(hosts, TriggerHostOwnedUnit.Key);
        var writer = replicas.First(replica => replica.Services != holder);
        var created = await writer.Client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Armed", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await created.Content.ReadCreatedWorkflowAsync();

        return new World(replicas, writer, TriggerHostPlacementFactory.TriggersOf(holder), workflow.Id);
    }

    private sealed class World(
        FencedReplica[] replicas, FencedReplica writer, RecordingTriggerFactory observedTriggers, Guid workflowId)
        : IAsyncDisposable
    {
        public FencedReplica Writer => writer;

        public RecordingTriggerFactory ObservedTriggers => observedTriggers;

        public async Task<AutomationResponse> CreateAutomationAsync()
        {
            var response = await writer.Client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
                "Pulse", null, workflowId, null,
                [new CreateAutomationTriggerRequest(RecordingTriggerFactory.TypeId, "{}")]));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<AutomationResponse>())!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var replica in replicas)
            {
                await replica.DisposeAsync();
            }
        }
    }
}
