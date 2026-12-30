using System.Collections.Concurrent;
using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.Tests.Helpers;

internal sealed class RecordingHelperRequests : IHelperEvaluationRequests
{
    private readonly ConcurrentQueue<Guid> requested = new();
    private readonly ConcurrentQueue<(Guid HelperId, DateTimeOffset ReportedAtUtc)> late = new();

    public IReadOnlyCollection<Guid> Requested => requested;

    public IReadOnlyCollection<(Guid HelperId, DateTimeOffset ReportedAtUtc)> Late => late;

    public bool AreReached { get; set; } = true;

    public Task<bool> RequestAsync(Guid helperId, DateTimeOffset? lateReportAtUtc = null)
    {
        requested.Enqueue(helperId);
        if (lateReportAtUtc is { } reportedAtUtc)
        {
            late.Enqueue((helperId, reportedAtUtc));
        }

        return Task.FromResult(AreReached);
    }
}
