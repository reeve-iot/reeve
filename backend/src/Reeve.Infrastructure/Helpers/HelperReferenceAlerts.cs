using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperReferenceAlerts(
    ReeveDbContext db,
    EfAlertRegistry alerts,
    ISystemClock clock)
{
    public const string Kind = "helper.reference_unresolved";

    private const int ReferencesShown = 5;

    private sealed record Stored(string? Name, string? References);

    private sealed record Subject(Guid Id, string Name, string DisplayName, Guid? AttachedToLogicalDeviceId);

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ids = await db.Helpers.AsNoTracking().Select(helper => helper.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var open = await OpenAlertSubjects.ReadAsync(db, Kind, "helperId", cancellationToken).ConfigureAwait(false);
        await SettleAsync([.. ids, .. open], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SettleAsync(IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
    {
        var ids = helperIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        var now = clock.UtcNow;
        var raises = await DeriveAsync(db, ids, now, cancellationToken).ConfigureAwait(false);
        var clears = ids.Where(id => !raises.ContainsKey(id))
            .Select(id => MissingReferenceNotes.FingerprintOf(HomeObjectKind.Helper, id).Hash).ToArray();
        await alerts.SettleWithinAsync([.. raises.Values], clears, now, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task NoteDevicesAsync(ReeveDbContext db, IBusinessEvents events, IReadOnlyCollection<Guid> deviceIds,
        CancellationToken cancellationToken)
    {
        var attached = await db.Helpers.AsNoTracking()
            .Where(helper => helper.AttachedToLogicalDeviceId != null && deviceIds.Contains(helper.AttachedToLogicalDeviceId.Value))
            .Select(helper => helper.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var readers = await ObjectMentions.HelpersAsync(db, [.. deviceIds, .. attached], cancellationToken).ConfigureAwait(false);
        Guid[] affected = [.. attached.Union(readers)];
        if (affected.Length > 0)
            events.Raise(db, new MissingReferencesChanged(HomeObjectKind.Helper, affected));
    }

    internal static async Task<Dictionary<Guid, AlertRaiseRequest>> DeriveAsync(ReeveDbContext db, IReadOnlyCollection<Guid> ids,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = await db.HelperExpressionDependencies.AsNoTracking().Where(dependency => ids.Contains(dependency.HelperId))
            .Select(dependency => new { dependency.HelperId, dependency.DependencyKey })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var references = rows.Select(row => HelperReference.Of(row.DependencyKey)).OfType<HelperReference>().Distinct().ToArray();
        var segments = references.OfType<HelperReference.Helper>().Select(reference => reference.Segment).ToArray();
        var named = ids.Concat(segments.Select(HelperIdSegment.Of).OfType<Guid>()).Distinct().ToArray();
        var helpers = await db.Helpers.AsNoTracking()
            .Where(helper => named.Contains(helper.Id) || segments.Contains(helper.Name))
            .Select(helper => new Subject(helper.Id, helper.Name, helper.DisplayName, helper.AttachedToLogicalDeviceId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var deviceIds = references.OfType<HelperReference.Device>().Select(reference => reference.Id)
            .Concat(helpers.Select(helper => helper.AttachedToLogicalDeviceId).OfType<Guid>()).Distinct().ToArray();
        var devices = await db.LogicalDevices.AsNoTracking().Where(device => deviceIds.Contains(device.Id))
            .Select(device => new { device.Id, device.FriendlyName, device.RetiredAtUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var lastDeviceNames = devices.ToDictionary(device => device.Id, device => device.FriendlyName);
        var helperNames = helpers.ToDictionary(helper => helper.Id, helper => helper.DisplayName);
        var lookup = new HelperNameLookup(
            devices.Where(device => device.RetiredAtUtc == null).Select(device => device.Id),
            helpers.Select(helper => (helper.Id, helper.Name, helper.AttachedToLogicalDeviceId)));

        string? Problem(HelperReference reference) => lookup.Find(reference) switch
        {
            HelperTarget.Found => null,
            HelperTarget.None => Missing(reference, lastDeviceNames, helperNames),
            HelperTarget.Several => Ambiguous(reference),
            var target => throw new InvalidOperationException($"Unknown helper target {target.GetType().Name}."),
        };

        var dependencies = rows.ToLookup(row => row.HelperId, row => row.DependencyKey);
        var wanted = new Dictionary<Guid, AlertRaiseRequest>();
        foreach (var helper in helpers.Where(helper => dependencies.Contains(helper.Id)))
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
            if (problems.Count > 0)
                wanted[helper.Id] = RequestFor(helper, Bounded(problems), now);
        }

        return wanted;
    }

    private static AlertRaiseRequest RequestFor(Subject helper, string references, DateTimeOffset now)
    {
        var kind = AlertKindCatalog.All[Kind];
        var message = AlertMessages.Fill(kind.MessageTemplate,
            new Dictionary<string, string> { ["name"] = helper.DisplayName, ["references"] = references });
        return new AlertRaiseRequest(MissingReferenceNotes.FingerprintOf(HomeObjectKind.Helper, helper.Id), kind.Severity!.Value,
            new AlertPayload(message, null, null, kind.DocumentationPath,
                JsonSerializer.Serialize(new Stored(helper.DisplayName, references))), now);
    }

    private static string Missing(
        HelperReference reference, IReadOnlyDictionary<Guid, string> lastDeviceNames, IReadOnlyDictionary<Guid, string> helperNames) =>
        reference switch
        {
            HelperReference.Device device =>
                lastDeviceNames.TryGetValue(device.Id, out var name)
                    ? $"the device '{name}', read by its id, no longer exists"
                    : "a device read by its id no longer exists",
            HelperReference.Helper helper when HelperIdSegment.Of(helper.Segment) is { } id =>
                helperNames.TryGetValue(id, out var name)
                    ? $"the helper '{name}', read by its id, belongs to a device that no longer exists"
                    : "a helper read by its id no longer exists",
            HelperReference.Helper helper => $"no helper is named '{helper.Segment}'",
            HelperReference.DeviceName { HelperName: null } named =>
                $"the expression names the device '{named.Name}'; point it at the device again",
            HelperReference.DeviceName named =>
                $"the expression names the device '{named.Name}' to reach its helper '{named.HelperName}'; point it at the helper again",
            _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
        };

    private static string Ambiguous(HelperReference reference) => reference switch
    {
        HelperReference.Helper helper => $"more than one helper is named '{helper.Segment}'",
        _ => throw new InvalidOperationException($"A reference of kind {reference.GetType().Name} cannot be ambiguous."),
    };

    private static string Bounded(IReadOnlyList<string> problems)
    {
        var shown = string.Join("; ", problems.Take(ReferencesShown));
        return problems.Count > ReferencesShown ? $"{shown}; and {problems.Count - ReferencesShown} more" : shown;
    }
}
