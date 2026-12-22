#pragma warning disable RWMACHINE001
using System.Text.Json;
using Orleans;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowRunDelivery")]
public sealed record WorkflowRunDelivery(
    [property: Id(0)] string Key,
    [property: Id(1)] long WaitSequence,
    [property: Id(2)] string? DataJson,
    [property: Id(3)] Dictionary<string, object?>? Variables);

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowRunHandBack")]
public sealed record WorkflowRunHandBack(
    [property: Id(0)] WorkflowRunDelivery[] Undelivered,
    [property: Id(1)] bool CancelPending,
    [property: Id(2)] bool AfterLost);

internal static class WorkflowRunDeliveries
{
    public static WorkflowRunDelivery ToGrain(MachineRunDelivery delivery) => new(
        delivery.Key,
        delivery.WaitSequence,
        delivery.Data is null ? null : JsonSerializer.Serialize(delivery.Data),
        delivery.Variables is null ? null : new Dictionary<string, object?>(delivery.Variables, StringComparer.Ordinal));

    public static MachineRunDelivery ToKernel(WorkflowRunDelivery delivery) => new(
        delivery.Key,
        delivery.WaitSequence,
        delivery.DataJson is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(delivery.DataJson)!
                .ToDictionary(entry => entry.Key, entry => (object?)entry.Value, StringComparer.Ordinal),
        delivery.Variables);
}
