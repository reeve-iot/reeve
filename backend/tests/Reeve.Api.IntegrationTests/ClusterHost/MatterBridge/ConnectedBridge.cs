using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Applications;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.MatterBridge.Protocol;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.IntegrationTests.ClusterHost.MatterBridge;

internal sealed class ConnectedBridge(Guid workloadInstanceId) : IWorkloadSessionHandle
{
    private readonly ConcurrentQueue<MatterBridgeExposeSnapshot> snapshots = new();

    public IReadOnlyCollection<MatterBridgeExposeSnapshot> Snapshots => snapshots;

    public CancellationToken ClosingToken => CancellationToken.None;

    public Guid InstanceId => workloadInstanceId;

    public Guid SessionId => Info.SessionId;

    public WorkloadSessionInfo Info { get; } = new(
        workloadInstanceId, Guid.NewGuid(), "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    public static async Task<ConnectedBridge> ConnectAsync(IServiceProvider replica)
    {
        await using var scope = replica.CreateAsyncScope();
        var application = new WorkloadApplication(
            Guid.NewGuid(), MatterBridgeWellKnownIds.ApplicationTypeId, "Matter bridge",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)), null, DateTimeOffset.UtcNow);
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync();
        var workload = WorkloadInstance.Create(
            Guid.NewGuid(), application.Id, MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, DateTimeOffset.UtcNow);
        await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>().AddAsync(workload);
        var bridge = new ConnectedBridge(workload.Id);
        await replica.GetRequiredService<IWorkloadSessionRegistry>().RegisterAsync(bridge);
        return bridge;
    }

    public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);

    public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (MatterBridgeSessionFrames.TryReadExposeSnapshot(envelope) is { IsSuccess: true, Payload: { } snapshot })
        {
            snapshots.Enqueue(snapshot);
        }

        return ValueTask.FromResult(true);
    }

    public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
