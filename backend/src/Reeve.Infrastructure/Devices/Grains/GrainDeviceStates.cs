using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed class GrainDeviceStates(
    IBackendCluster cluster, DeviceStateWriter writer, BackendReplicas replicas, IHostApplicationLifetime lifetime)
    : ILiveDeviceStates
{
    public async Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
        IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken)
    {
        var readings = await Task.WhenAll(devices.Select(async device =>
                (device.LogicalDeviceId, Reading: await Grain(device.LogicalDeviceId).ReadAsync([.. device.SourceIds]))))
            .WaitAsync(cancellationToken);
        return readings.ToDictionary(pair => pair.LogicalDeviceId, pair => pair.Reading);
    }

    public async Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
        Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken) =>
        await Grain(logicalDeviceId).ReportAsync([.. reports.Select(Stamped)]).WaitAsync(cancellationToken);

    public UnwrittenDeviceStates Unwritten() => writer.Unwritten();

    public Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command) =>
        Grain(logicalDeviceId).AcceptedAsync(command);

    public Task FinishedAsync(Guid logicalDeviceId, FinishedDeviceCommand command) =>
        Grain(logicalDeviceId).FinishedAsync(command);

    public async Task<IReadOnlyList<HeldSourceState>> AttachAsync(Guid logicalDeviceId, WaitingRun run) =>
        await Grain(logicalDeviceId).AttachAsync(run);

    public Task DetachAsync(Guid logicalDeviceId, Guid executionId, long waitSequence) =>
        Grain(logicalDeviceId).DetachAsync(executionId, waitSequence);

    public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds) =>
        Task.WhenAll(logicalDeviceIds.Select(id => Grain(id).ResetAsync()));

    private DeviceReport Stamped(DeviceReport report) =>
        report.FromActiveSource && !lifetime.ApplicationStopping.IsCancellationRequested
            ? report with { TakenBy = replicas.Own }
            : report;

    private IDeviceGrain Grain(Guid logicalDeviceId) => cluster.Grains.GetGrain<IDeviceGrain>(logicalDeviceId);
}
