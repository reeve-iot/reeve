using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Plugins;

internal static class PreparedStateReports
{
    public static async Task<DeviceReportAnswer?[]> SendAsync(
        ILiveDeviceStates liveStates,
        IReadOnlyList<PreparedStateUpdate> prepared,
        StateBatchOutcome outcome,
        CancellationToken cancellationToken)
    {
        var answers = new DeviceReportAnswer?[prepared.Count];
        var devices = await Task.WhenAll(Enumerable.Range(0, prepared.Count)
            .GroupBy(index => prepared[index].State.Resolution.LogicalDeviceId)
            .Select(device => SendToDeviceAsync(liveStates, device.Key, [.. device], prepared, cancellationToken)));
        foreach (var device in devices)
        {
            if (device.Failure is { } failure)
            {
                outcome.LeaveUnanswered(device.Positions.Select(index => prepared[index].State.Update.DeviceSourceId), failure);
                continue;
            }

            for (var index = 0; index < device.Positions.Length; index++)
            {
                answers[device.Positions[index]] = device.Answers[index];
            }
        }

        return answers;
    }

    private static async Task<DeviceAnswers> SendToDeviceAsync(
        ILiveDeviceStates liveStates,
        Guid logicalDeviceId,
        int[] positions,
        IReadOnlyList<PreparedStateUpdate> prepared,
        CancellationToken cancellationToken)
    {
        try
        {
            var reports = positions.Select(index => prepared[index].ToReport()).ToArray();
            return new DeviceAnswers(positions, await liveStates.ReportAsync(logicalDeviceId, reports, cancellationToken), Failure: null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new DeviceAnswers(positions, [], exception);
        }
    }

    private sealed record DeviceAnswers(int[] Positions, IReadOnlyList<DeviceReportAnswer> Answers, Exception? Failure);
}
