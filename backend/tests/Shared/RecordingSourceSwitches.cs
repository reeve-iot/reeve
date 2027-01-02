using System.Collections.Concurrent;
using Reeve.Infrastructure.Devices;

namespace Reeve.Tests.Shared;

internal sealed class RecordingSourceSwitches : IActiveSourceSwitches
{
    private readonly ConcurrentQueue<Guid> announced = new();
    private readonly ConcurrentQueue<Guid> fedBefore = new();

    public IReadOnlyCollection<Guid> Announced => announced;

    public IReadOnlyCollection<Guid> AlreadyFed => fedBefore;

    public Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, IReadOnlySet<Guid>? alreadyFed = null)
    {
        foreach (var id in logicalDeviceIds)
        {
            announced.Enqueue(id);
        }

        foreach (var id in alreadyFed ?? new HashSet<Guid>())
        {
            fedBefore.Enqueue(id);
        }

        return Task.CompletedTask;
    }
}
