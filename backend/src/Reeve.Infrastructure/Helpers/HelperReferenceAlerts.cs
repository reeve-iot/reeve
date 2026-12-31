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
            .Where(device => device.RetiredAtUtc == null)
            .Select(device => new { device.Id, device.FriendlyName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var deviceNames = devices.ToDictionary(device => device.Id, device => device.FriendlyName);
        var deviceCounts = devices.CountBy(device => device.FriendlyName, StringComparer.Ordinal)
            .ToDictionary(StringComparer.Ordinal);
        var standaloneCounts = helpers.Where(helper => helper.AttachedToLogicalDeviceId is null)
            .CountBy(helper => helper.Name, StringComparer.Ordinal)
            .ToDictionary(StringComparer.Ordinal);
        var attachedCounts = helpers
            .SelectMany(helper => helper.AttachedToLogicalDeviceId is { } id && deviceNames.TryGetValue(id, out var owner)
                ? new[] { (Device: owner, helper.Name) }
                : [])
            .CountBy(pair => pair)
            .ToDictionary();

        string? Problem(HelperReference reference) => reference switch
        {
            HelperReference.Device device => Describe(deviceCounts.GetValueOrDefault(device.DeviceName),
                $"no device is named '{device.DeviceName}'", $"more than one device is named '{device.DeviceName}'"),
            HelperReference.Standalone helper => Describe(standaloneCounts.GetValueOrDefault(helper.Name),
                $"no helper is named '{helper.Name}'", $"more than one helper is named '{helper.Name}'"),
            HelperReference.Attached helper => Describe(attachedCounts.GetValueOrDefault((helper.DeviceName, helper.Name)),
                $"no helper '{helper.Name}' of a device named '{helper.DeviceName}' exists",
                $"more than one helper '{helper.Name}' belongs to a device named '{helper.DeviceName}'"),
            _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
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
                .Order(StringComparer.Ordinal)
                .ToList();
            if (problems.Count == 0) continue;
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["helperId"] = helper.Id.ToString("D") });
            desired[fingerprint.Hash] = new Desired(fingerprint, helper.DisplayName, Bounded(problems));
        }

        return desired;
    }

    private static string? Describe(int matches, string none, string several) => matches switch
    {
        0 => none,
        1 => null,
        _ => several,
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
