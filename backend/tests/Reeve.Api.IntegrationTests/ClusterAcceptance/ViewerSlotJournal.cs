using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed record ViewerRenewal(string ReplicaId, Guid DeviceId, CameraSlotRenewalResult Result, long At);

internal sealed class ViewerSlotJournal
{
    private readonly ConcurrentQueue<ViewerRenewal> renewals = new();

    public IReadOnlyList<ViewerRenewal> Renewals => [.. renewals];

    public static TimeSpan SlotTtlOf(IServiceProvider host) =>
        ((RecordingGate)host.GetRequiredService<ICameraViewerSlotGate>()).Inner.SlotTtl;

    internal void Install(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ServiceType == typeof(ICameraViewerSlotGate) && !services[i].IsKeyedService)
            {
                services[i] = ServiceDescriptor.Singleton<ICameraViewerSlotGate>(provider => new RecordingGate(
                    ActivatorUtilities.CreateInstance<ClusterCameraViewerSlotGate>(provider),
                    this,
                    provider.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!));
                return;
            }
        }

        throw new InvalidOperationException("The host registers no ICameraViewerSlotGate to record.");
    }

    private sealed class RecordingGate(ClusterCameraViewerSlotGate inner, ViewerSlotJournal journal, string replicaId) : ICameraViewerSlotGate
    {
        public ClusterCameraViewerSlotGate Inner => inner;

        public TimeSpan RenewInterval => inner.RenewInterval;

        public Task<bool> TryAcquireAsync(
            Guid deviceId, string slotToken, int maxConcurrent, CancellationToken cancellationToken, CameraSlotBudget budget = CameraSlotBudget.LiveViewer) =>
            inner.TryAcquireAsync(deviceId, slotToken, maxConcurrent, cancellationToken, budget);

        public async Task<CameraSlotRenewalResult> RenewAsync(
            Guid deviceId, string slotToken, int maxConcurrent, CameraSlotBudget budget = CameraSlotBudget.LiveViewer)
        {
            var result = await inner.RenewAsync(deviceId, slotToken, maxConcurrent, budget);
            journal.renewals.Enqueue(new ViewerRenewal(replicaId, deviceId, result, Stopwatch.GetTimestamp()));
            return result;
        }

        public Task ReleaseAsync(Guid deviceId, string slotToken, CameraSlotBudget budget = CameraSlotBudget.LiveViewer) =>
            inner.ReleaseAsync(deviceId, slotToken, budget);
    }
}
