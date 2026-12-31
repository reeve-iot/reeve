using System.Collections.Concurrent;
using Reeve.Infrastructure.Devices;

namespace Reeve.Tests.Shared;

internal sealed class RecordingDefinitionAnnouncer : IDeviceDefinitionAnnouncer
{
    private readonly ConcurrentQueue<Guid> announced = new();

    public IReadOnlyCollection<Guid> Announced => announced;

    public Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken cancellationToken = default)
    {
        foreach (var id in logicalDeviceIds)
        {
            announced.Enqueue(id);
        }

        return Task.CompletedTask;
    }
}
