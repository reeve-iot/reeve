using System.Collections.Concurrent;
using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.Tests.Helpers;

internal sealed class RecordingHelperRequests : IHelperEvaluationRequests
{
    private readonly ConcurrentQueue<Guid> requested = new();
    private readonly ConcurrentQueue<Guid> requestedAfterSwitch = new();

    public IReadOnlyCollection<Guid> Requested => requested;

    public IReadOnlyCollection<Guid> RequestedAfterSwitch => requestedAfterSwitch;

    public bool AreReached { get; set; } = true;

    public Task<bool> RequestAsync(Guid helperId)
    {
        requested.Enqueue(helperId);
        return Task.FromResult(AreReached);
    }

    public Task<bool> RequestAfterSwitchAsync(Guid helperId, Guid logicalDeviceId)
    {
        requestedAfterSwitch.Enqueue(helperId);
        return RequestAsync(helperId);
    }
}
