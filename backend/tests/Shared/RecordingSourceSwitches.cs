using System.Collections.Concurrent;
using Reeve.Infrastructure.Devices;

namespace Reeve.Tests.Shared;

internal sealed class RecordingSourceSwitches : IActiveSourceSwitches
{
    private readonly ConcurrentQueue<Guid> announced = new();

    public IReadOnlyCollection<Guid> Announced => announced;

    public Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds)
    {
        foreach (var id in logicalDeviceIds)
        {
            announced.Enqueue(id);
        }

        return Task.CompletedTask;
    }

    public Task AnnounceAsync(IReadOnlyDictionary<Guid, SwitchReport> reportsByLogicalDevice) => AnnounceAsync([.. reportsByLogicalDevice.Keys]);
}
