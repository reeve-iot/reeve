using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

internal sealed class BridgeSessions
{
    private volatile WorkloadSessionInfo? current;
    private int locates;

    public BridgeSessions()
    {
        Workloads.Known(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId).Returns(BridgeId);
        Workloads.FindAsync(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, Arg.Any<CancellationToken>())
            .Returns((Guid?)BridgeId);
        Workloads.IsCurrentAsync(
                BridgeId, MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, Arg.Any<CancellationToken>())
            .Returns(true);
        Registry.LocateAsync(BridgeId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref locates);
            return ValueTask.FromResult(Location);
        });
        Registry.GetSessionAsync(BridgeId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(current));
    }

    public static Guid BridgeId { get; } = Guid.Parse("6d6a1c52-9a3f-4f0e-8a53-0f3f6f0f2b11");

    public IWorkloadSessionRegistry Registry { get; } = Substitute.For<IWorkloadSessionRegistry>();

    public IApplicationWorkloadLocator Workloads { get; } = Substitute.For<IApplicationWorkloadLocator>();

    public AdapterSessionLocation Location { get; set; } = new AdapterSessionLocation.Nowhere();

    public int Locates => Volatile.Read(ref locates);

    public WorkloadSessionInfo Open()
    {
        var session = SessionOf(BridgeId);
        current = session;
        Location = new AdapterSessionLocation.Here();
        Announce(session);
        return session;
    }

    public void OpenAnotherWorkload() => Announce(SessionOf(Guid.NewGuid()));

    public void Close(WorkloadSessionInfo session)
    {
        if (current == session)
        {
            current = null;
            Location = new AdapterSessionLocation.Nowhere();
        }

        Registry.LocalSessionClosed += Raise.Event<Action<WorkloadSessionInfo>>(session);
    }

    private void Announce(WorkloadSessionInfo session) =>
        Registry.LocalSessionOpened += Raise.Event<Action<WorkloadSessionInfo>>(session);

    private static WorkloadSessionInfo SessionOf(Guid instanceId) => new(
        instanceId, Guid.NewGuid(), "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
}
