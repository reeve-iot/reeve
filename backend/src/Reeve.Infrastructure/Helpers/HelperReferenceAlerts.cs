using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperReferenceAlerts(
    ReeveDbContext db,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    ISystemClock clock)
{
    public const string Kind = "helper.reference_unresolved";

    private const int ReferencesShown = 5;

    private sealed record Desired(AlertFingerprint Fingerprint, string Name, string References);

    private sealed record Stored(string? Name, string? References);

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[Kind];
        var desired = await DeriveAsync(kind, cancellationToken).ConfigureAwait(false);
        var open = (await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false))
            .ToDictionary(item => item.Fingerprint, StringComparer.Ordinal);
        var now = clock.UtcNow;

        foreach (var alert in desired.Values)
        {
            var stored = new Stored(alert.Name, alert.References);
            if (open.TryGetValue(alert.Fingerprint.Hash, out var existing) && Read(existing.MetadataJson) == stored) continue;
            var message = AlertMessages.Fill(kind.MessageTemplate,
                new Dictionary<string, string> { ["name"] = alert.Name, ["references"] = alert.References });
            await alerts.RaiseAsync(new AlertRaiseRequest(alert.Fingerprint, kind.Severity!.Value,
                new AlertPayload(message, null, null, kind.DocumentationPath, JsonSerializer.Serialize(stored)), now),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        foreach (var stale in open.Values.Where(item => !desired.ContainsKey(item.Fingerprint)))
            await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, Desired>> DeriveAsync(AlertKindDefinition kind, CancellationToken cancellationToken)
    {
        var rows = await db.HelperExpressionDependencies.AsNoTracking()
            .Select(dependency => new { dependency.HelperId, dependency.DependencyKey })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var helpers = await db.Helpers.AsNoTracking()
            .Select(helper => new { helper.Id, helper.Name, helper.DisplayName, helper.AttachedToLogicalDeviceId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var devices = await db.LogicalDevices.AsNoTracking()
            .Select(device => new { device.Id, device.FriendlyName, device.RetiredAtUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var lastDeviceNames = devices.ToDictionary(device => device.Id, device => device.FriendlyName);
        var helperNames = helpers.ToDictionary(helper => helper.Id, helper => helper.DisplayName);

        var lookup = new HelperNameLookup(
            devices.Where(device => device.RetiredAtUtc == null).Select(device => (device.Id, device.FriendlyName)),
            helpers.Select(helper => (helper.Id, helper.Name, helper.AttachedToLogicalDeviceId)));

        string? Problem(HelperReference reference) => lookup.Find(reference) switch
        {
            HelperTarget.Found => null,
            HelperTarget.None => Missing(reference, lastDeviceNames, helperNames),
            HelperTarget.Several => Ambiguous(reference),
            var target => throw new InvalidOperationException($"Unknown helper target {target.GetType().Name}."),
        };

        var dependencies = rows.ToLookup(row => row.HelperId, row => row.DependencyKey);
        var desired = new Dictionary<string, Desired>(StringComparer.Ordinal);
        foreach (var helper in helpers)
        {
            var problems = dependencies[helper.Id]
                .Select(HelperReference.Of)
                .OfType<HelperReference>()
                .Distinct()
                .Select(Problem)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (problems.Count == 0) continue;
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["helperId"] = helper.Id.ToString("D") });
            desired[fingerprint.Hash] = new Desired(fingerprint, helper.DisplayName, Bounded(problems));
        }

        return desired;
    }

    private static string Missing(
        HelperReference reference, IReadOnlyDictionary<Guid, string> lastDeviceNames, IReadOnlyDictionary<Guid, string> helperNames) =>
        reference switch
        {
            HelperReference.Device device when HelperIdSegment.Of(device.DeviceName) is { } id =>
                lastDeviceNames.TryGetValue(id, out var name)
                    ? $"the device '{name}', read by its id, no longer exists"
                    : "a device read by its id no longer exists",
            HelperReference.Device device => $"no device is named '{device.DeviceName}'",
            HelperReference.Standalone helper when HelperIdSegment.Of(helper.Name) is { } id =>
                helperNames.TryGetValue(id, out var name)
                    ? $"the helper '{name}', read by its id, belongs to a device that no longer exists"
                    : "a helper read by its id no longer exists",
            HelperReference.Standalone helper => $"no helper is named '{helper.Name}'",
            HelperReference.Attached helper => $"no helper '{helper.Name}' of a device named '{helper.DeviceName}' exists",
            _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
        };

    private static string Ambiguous(HelperReference reference) => reference switch
    {
        HelperReference.Device device => $"more than one device is named '{device.DeviceName}'",
        HelperReference.Standalone helper => $"more than one helper is named '{helper.Name}'",
        HelperReference.Attached helper => $"more than one helper '{helper.Name}' belongs to a device named '{helper.DeviceName}'",
        _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
    };

    private static string Bounded(IReadOnlyList<string> problems)
    {
        var shown = string.Join("; ", problems.Take(ReferencesShown));
        return problems.Count > ReferencesShown ? $"{shown}; and {problems.Count - ReferencesShown} more" : shown;
    }

    private static Stored? Read(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<Stored>(metadataJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
