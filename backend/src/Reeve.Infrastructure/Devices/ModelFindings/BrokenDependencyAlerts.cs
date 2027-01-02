using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class BrokenDependencyAlerts(ReeveDbContext db, EfAlertRegistry alerts, ISystemClock clock) : IFollow<FindingsChanged>
{
    private const string Kind = "device.dependencies_broken";
    private const int FindingSample = 50;

    private sealed record Subject(string Name, bool IsRetired, string? ReplacementName);

    private sealed record OpenError(Guid DeviceId, string ObjectType, Guid ObjectId, string Reference, string Code);

    internal static AlertFingerprint FingerprintOf(Guid deviceId) =>
        AlertFingerprint.Create(AlertKindCatalog.All[Kind], new Dictionary<string, string?> { ["deviceId"] = deviceId.ToString("D") });

    public Task HandleAsync(FindingsChanged happened, IEventContext context, CancellationToken ct) => SettleAsync(happened.DeviceIds, ct);

    public async Task SettleNamingAsync(IReadOnlyCollection<Guid> namedIds, CancellationToken cancellationToken)
    {
        var replaced = await db.LogicalDevices.AsNoTracking()
            .Where(device => device.ReplacedByDeviceId != null && namedIds.Contains(device.ReplacedByDeviceId.Value))
            .Select(device => device.Id).ToListAsync(cancellationToken);
        var candidates = namedIds.Concat(replaced).Distinct().ToDictionary(id => FingerprintOf(id).Hash);
        var hashes = candidates.Keys.ToArray();
        var open = await db.AlertRows.AsNoTracking().Where(row => row.Active && hashes.Contains(row.Fingerprint))
            .Select(row => row.Fingerprint).ToListAsync(cancellationToken);
        await SettleAsync([.. open.Select(hash => candidates[hash])], cancellationToken);
    }

    public async Task SettleAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var ids = deviceIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        var subjects = await ReadSubjectsAsync(ids, cancellationToken);
        var errors = (await db.DeviceModelFindings.AsNoTracking()
                .Where(finding => ids.Contains(finding.DeviceId) && finding.ClearedAtUtc == null && finding.Severity == FindingSeverity.Error)
                .Select(finding => new OpenError(finding.DeviceId, finding.ObjectType, finding.ObjectId, finding.Reference, finding.Code))
                .ToListAsync(cancellationToken))
            .ToLookup(error => error.DeviceId);
        var raises = new List<AlertRaiseRequest>();
        var clears = new List<string>();
        foreach (var id in ids)
        {
            if (subjects.TryGetValue(id, out var subject) && errors[id].Any()) raises.Add(RequestFor(id, subject, errors[id].ToArray()));
            else clears.Add(FingerprintOf(id).Hash);
        }

        await alerts.SettleWithinAsync(raises, clears, clock.UtcNow, cancellationToken);
    }

    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var withErrors = await db.DeviceModelFindings.AsNoTracking()
            .Where(finding => finding.ClearedAtUtc == null && finding.Severity == FindingSeverity.Error)
            .Select(finding => finding.DeviceId).Distinct().ToListAsync(cancellationToken);
        var parameters = await db.AlertRows.AsNoTracking().Where(row => row.Kind == Kind && row.Active)
            .Select(row => row.ParametersJson).ToListAsync(cancellationToken);
        var ids = new HashSet<Guid>(withErrors);
        foreach (var json in parameters)
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (values is not null && values.TryGetValue("deviceId", out var raw) && Guid.TryParse(raw, out var id)) ids.Add(id);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SettleAsync(ids.Order().ToArray(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ids.Count;
    }

    private async Task<Dictionary<Guid, Subject>> ReadSubjectsAsync(Guid[] ids, CancellationToken cancellationToken)
    {
        var devices = await db.LogicalDevices.AsNoTracking().Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.FriendlyName, IsRetired = item.RetiredAtUtc != null, item.ReplacedByDeviceId })
            .ToListAsync(cancellationToken);
        var wanted = devices.Where(item => item.IsRetired).Select(item => item.ReplacedByDeviceId).OfType<Guid>().Distinct().ToArray();
        var replacements = wanted.Length == 0
            ? []
            : await db.LogicalDevices.AsNoTracking().Where(item => wanted.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => item.FriendlyName, cancellationToken);
        return devices.ToDictionary(item => item.Id, item => new Subject(item.FriendlyName, item.IsRetired,
            item.IsRetired && item.ReplacedByDeviceId is { } replacement ? replacements.GetValueOrDefault(replacement) : null));
    }

    private AlertRaiseRequest RequestFor(Guid deviceId, Subject subject, IReadOnlyList<OpenError> errors)
    {
        var kind = AlertKindCatalog.All[Kind];
        var metadata = JsonSerializer.Serialize(new
        {
            findings = errors.OrderBy(error => error.ObjectType, StringComparer.Ordinal).ThenBy(error => error.ObjectId)
                .ThenBy(error => error.Reference, StringComparer.Ordinal).Take(FindingSample)
                .Select(error => new { objectType = error.ObjectType, objectId = error.ObjectId, code = error.Code }),
        });
        var objectCount = errors.Select(error => (error.ObjectType, error.ObjectId)).Distinct().Count();
        return new AlertRaiseRequest(FingerprintOf(deviceId), IssueSeverity.Error,
            new AlertPayload(Render(kind, subject, objectCount), null, null, kind.DocumentationPath, metadata), clock.UtcNow);
    }

    private static string Render(AlertKindDefinition kind, Subject subject, int objectCount)
    {
        var template = subject.IsRetired && kind.RetiredSubjectMessageTemplate is { } retired ? retired : kind.MessageTemplate;
        if (subject is { IsRetired: true, ReplacementName: null })
            template = template.Replace("'{replacement}'", "a device that has since been removed");
        return AlertMessages.Fill(template, new Dictionary<string, string>
        {
            ["device"] = subject.Name,
            ["replacement"] = subject.ReplacementName ?? string.Empty,
            ["n"] = objectCount.ToString(CultureInfo.InvariantCulture),
        });
    }
}
