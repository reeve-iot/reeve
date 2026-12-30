using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Devices.CommandLog;

internal static class CommandLogResponses
{
    public const int Shown = 20;

    public static DeviceCommandLogResponse[] Of(
        IEnumerable<DeviceCommandLog> stored, IEnumerable<FinishedDeviceCommand> finished, SenderNames senders) =>
    [
        .. stored.Select(FinishedDeviceCommand.Of)
            .Concat(finished)
            .DistinctBy(command => command.Id)
            .OrderByDescending(command => command.CreatedAtUtc)
            .Take(Shown)
            .Select(command => Map(command, senders)),
    ];

    private static DeviceCommandLogResponse Map(FinishedDeviceCommand command, SenderNames senders)
    {
        var (status, failureReason) = command.Status == CommandExecutionStatus.Pending
            ? (CommandExecutionStatus.TimedOut, DeviceCommandLog.InterruptedReason)
            : (command.Status, command.FailureReason);
        return new DeviceCommandLogResponse(
            command.Id, command.CommandName, status.ToString(), command.PayloadJson, failureReason,
            command.CreatedAtUtc, command.CompletedAtUtc)
        {
            RequestedBy = senders.Of(command.RequestedByUserId),
        };
    }
}
