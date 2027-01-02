using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal sealed record KeptDeviceChanged(Guid DeviceId);

internal sealed class DeviceKeptForMetersAlerts(ReeveDbContext db, EfAlertRegistry alerts, ISystemClock clock)
    : IFollow<KeptDeviceChanged>, IFollow<DeviceRemoved>
{
    public const string Code = "device.kept_for_meters";

    private const string FixHint = "Point the meters at another device or delete them, then delete the device. "
        + "The alert clears when the device is deleted or its plugin reports it again.";

    private static AlertKindDefinition Kind => AlertKindCatalog.All[Code];

    public static bool IsOpenFor(OpenAlertState? open, Guid deviceId) =>
        open?.Open([Code]).Any(alert => alert.Parameters.GetValueOrDefault("deviceId") == deviceId.ToString("D")) == true;

    async Task IFollow<KeptDeviceChanged>.HandleAsync(KeptDeviceChanged happened, IEventContext context, CancellationToken ct)
    {
        var raise = await DeriveAsync(happened.DeviceId, ct).ConfigureAwait(false);
        await (raise is null
            ? ClearAsync([happened.DeviceId], ct)
            : alerts.SettleWithinAsync([raise], [], clock.UtcNow, ct)).ConfigureAwait(false);
    }

    Task IFollow<DeviceRemoved>.HandleAsync(DeviceRemoved happened, IEventContext context, CancellationToken ct) =>
        ClearAsync(happened.Ids(), ct);

    private Task ClearAsync(IReadOnlyList<Guid> deviceIds, CancellationToken cancellationToken) =>
        alerts.SettleWithinAsync([], [.. deviceIds.Select(id => FingerprintOf(id).Hash)], clock.UtcNow, cancellationToken);

    private async Task<AlertRaiseRequest?> DeriveAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var unreachable = db.LogicalDevices.AsNoTracking()
            .Where(device => device.Id == deviceId && device.Sources.All(source => source.Health == SourceHealth.Offline));
        var name = await unreachable.Select(device => device.FriendlyName).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (name is null) return null;
        var meters = await LogicalDeviceRemoval.MetersReadingFromAsync(db, unreachable.Select(device => device.Id), cancellationToken)
            .ConfigureAwait(false);
        if (meters.Count == 0) return null;

        var message = AlertMessages.Fill(Kind.MessageTemplate, new Dictionary<string, string>
        {
            ["device"] = name,
            ["meters"] = string.Join(", ", meters.Select(meter => $"'{meter}'")),
        });
        return new AlertRaiseRequest(FingerprintOf(deviceId), IssueSeverity.Warning,
            new AlertPayload(message, FixHint, null, Kind.DocumentationPath, null), clock.UtcNow);
    }

    internal static AlertFingerprint FingerprintOf(Guid deviceId) =>
        AlertFingerprint.Create(Kind, new Dictionary<string, string?> { ["deviceId"] = deviceId.ToString("D") });
}
