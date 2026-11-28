using System.Collections.Concurrent;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

internal sealed class TestSessionOwner : IWorkloadSessionOwner
{
    private int snapshotRequests;

    public TestSessionOwner(SnapshotPayload? snapshot = null)
    {
        Snapshot = snapshot ?? new SnapshotPayload(
            new[] { new DiscoveredDeviceMessage("dev-1", "TestVendor", FriendlyName: "Test Device") },
            new[] { new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["value"] = 42 }) });
    }

    public SnapshotPayload Snapshot { get; }

    public int SnapshotRequests => Volatile.Read(ref snapshotRequests);

    public ConcurrentQueue<AdapterCommand> HandledCommands { get; } = new();

    public ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref snapshotRequests);
        return ValueTask.FromResult(Snapshot);
    }

    public ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        HandledCommands.Enqueue(command);
        var response = new AdapterCommandResponse(
            command.CorrelationId,
            Success: true,
            PayloadJson: command.PayloadJson);
        return ValueTask.FromResult(response);
    }
}
