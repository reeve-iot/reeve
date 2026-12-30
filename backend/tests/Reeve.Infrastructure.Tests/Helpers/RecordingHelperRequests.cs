using System.Collections.Concurrent;
using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.Tests.Helpers;

internal sealed class RecordingHelperRequests : IHelperEvaluationRequests
{
    private readonly ConcurrentQueue<Guid> requested = new();
    private readonly ConcurrentQueue<(Guid HelperId, DateTimeOffset ReportedAtUtc)> late = new();
    private readonly ConcurrentQueue<Guid> requestedAfterSwitch = new();

    public IReadOnlyCollection<Guid> Requested => requested;

    public IReadOnlyCollection<(Guid HelperId, DateTimeOffset ReportedAtUtc)> Late => late;

    public IReadOnlyCollection<Guid> RequestedAfterSwitch => requestedAfterSwitch;

    public bool AreReached { get; set; } = true;

    public Task<bool> RequestAsync(Guid helperId, ChangedHelperInput? input = null)
    {
        requested.Enqueue(helperId);
        if (input?.LateReportAtUtc is { } reportedAtUtc)
        {
            late.Enqueue((helperId, reportedAtUtc));
        }

        return Task.FromResult(AreReached);
    }

    public Task<bool> RequestAfterSwitchAsync(Guid helperId, Guid logicalDeviceId, DateTimeOffset? lateReportAtUtc = null)
    {
        requestedAfterSwitch.Enqueue(helperId);
        return RequestAsync(helperId, new ChangedHelperInput(logicalDeviceId, lateReportAtUtc));
    }
}
