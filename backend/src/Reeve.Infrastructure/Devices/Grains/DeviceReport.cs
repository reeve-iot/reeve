using Orleans;
using Orleans.Runtime;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.Grains;

[GenerateSerializer, Immutable, Alias("reeve.device.DeviceReport")]
public sealed record DeviceReport(
    [property: Id(0)] Guid SourceId,
    [property: Id(1)] string? RawPayloadJson,
    [property: Id(2)] string? TypedStateJson,
    [property: Id(3)] DateTimeOffset CapturedAtUtc,
    [property: Id(4)] DateTimeOffset? ObservedAtUtc,
    [property: Id(5)] string[] Properties,
    [property: Id(6)] DateTimeOffset? ReportedAtUtc = null,
    [property: Id(7)] bool FromActiveSource = false,
    [property: Id(8)] SiloAddress? TakenBy = null);

[GenerateSerializer, Immutable, Alias("reeve.device.WaitingRun")]
public sealed record WaitingRun(
    [property: Id(0)] Guid ExecutionId,
    [property: Id(1)] string Property,
    [property: Id(2)] long WaitSequence,
    [property: Id(3)] Guid OwnerId);

[GenerateSerializer, Immutable, Alias("reeve.device.AcceptedDeviceCommand")]
public sealed record AcceptedDeviceCommand(
    [property: Id(0)] string PayloadJson,
    [property: Id(1)] DateTimeOffset IssuedAtUtc);

[GenerateSerializer, Immutable, Alias("reeve.device.FinishedDeviceCommand")]
public sealed record FinishedDeviceCommand(
    [property: Id(0)] Guid Id,
    [property: Id(1)] Guid? SourceId,
    [property: Id(2)] Guid? RequestedByUserId,
    [property: Id(3)] string CommandName,
    [property: Id(4)] string? PayloadJson,
    [property: Id(5)] CommandExecutionStatus Status,
    [property: Id(6)] string? FailureReason,
    [property: Id(7)] DateTimeOffset CreatedAtUtc,
    [property: Id(8)] DateTimeOffset? CompletedAtUtc)
{
    public static FinishedDeviceCommand Of(DeviceCommandLog row) => new(
        row.Id, row.DeviceSourceId, row.RequestedByUserId, row.CommandName, row.PayloadJson, row.Status, row.FailureReason,
        row.CreatedAtUtc, row.CompletedAtUtc);
}
