using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public interface IDeviceKeptForMetersAlerts
{
    Task KeptAsync(Guid deviceId, string deviceName, IReadOnlyList<string> meterNames, CancellationToken cancellationToken);

    Task<int> ReconcileAsync(CancellationToken cancellationToken);
}

public interface IDeviceKeptForMetersFacts
{
    Task<IReadOnlySet<Guid>> ReadStillKeptAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken);
}

public sealed class DeviceKeptForMetersAlerts(
    IDeviceKeptForMetersFacts facts,
    IAlertRegistry alerts,
    IConfigView<OpenAlertState> openAlerts,
    ISystemClock clock,
    ILogger<DeviceKeptForMetersAlerts> logger) : IDeviceKeptForMetersAlerts
{
    public const string Code = "device.kept_for_meters";

    private const string FixHint = "Point the meters at another device or delete them, then delete the device. "
        + "The alert clears when the device is deleted or its plugin reports it again.";

    private static AlertKindDefinition Kind => AlertKindCatalog.All[Code];

    public async Task KeptAsync(Guid deviceId, string deviceName, IReadOnlyList<string> meterNames, CancellationToken cancellationToken)
    {
        try
        {
            var message = AlertMessages.Fill(Kind.MessageTemplate, new Dictionary<string, string>
            {
                ["device"] = deviceName,
                ["meters"] = string.Join(", ", meterNames.Select(name => $"'{name}'")),
            });
            await alerts.RaiseAsync(new AlertRaiseRequest(FingerprintOf(deviceId), IssueSeverity.Warning,
                new AlertPayload(message, FixHint, null, Kind.DocumentationPath, null), clock.UtcNow),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The kept-for-meters alert for device {DeviceId} was not raised.", deviceId);
        }
    }

    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var open = new List<Guid>();
        foreach (var row in openAlerts.TryGet()?.Open([Code]) ?? [])
            if (row.Parameters.TryGetValue("deviceId", out var value) && Guid.TryParse(value, out var deviceId))
                open.Add(deviceId);
        if (open.Count == 0) return 0;

        var kept = await facts.ReadStillKeptAsync(open, cancellationToken).ConfigureAwait(false);
        var cleared = 0;
        foreach (var deviceId in open.Where(id => !kept.Contains(id)))
        {
            await alerts.ClearAsync(FingerprintOf(deviceId).Hash, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
            cleared++;
        }
        return cleared;
    }

    private static AlertFingerprint FingerprintOf(Guid deviceId) =>
        AlertFingerprint.Create(Kind, new Dictionary<string, string?> { ["deviceId"] = deviceId.ToString("D") });
}

public sealed class EfDeviceKeptForMetersFacts(ReeveDbContext db) : IDeviceKeptForMetersFacts
{
    public async Task<IReadOnlySet<Guid>> ReadStillKeptAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var kept = await db.LogicalDevices.AsNoTracking()
            .Where(device => deviceIds.Contains(device.Id) && device.Sources.All(source => source.Health == SourceHealth.Offline))
            .Select(device => device.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return kept.ToHashSet();
    }
}
