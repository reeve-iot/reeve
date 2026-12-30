using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

internal static class AdapterSessions
{
    public static async Task<AdapterSessionStates> AfterSnapshotAsync(this IWorkloadSessionSink sink, Guid workloadInstanceId)
    {
        var session = new AdapterSessionStates(workloadInstanceId);
        await sink.OnSnapshotAsync(session, new SnapshotPayloadEnvelope([], []));
        return session;
    }
}
