using Reeve.Application.Automations;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperExpressionSchemaProvider : IHelperExpressionSchemaProvider
{
    private const string NamespaceNodeKind = "namespace";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authorizationService;

    public HelperExpressionSchemaProvider(
        ReeveDbContext db,
        IAuthorizationService authorizationService)
    {
        this.db = db;
        this.authorizationService = authorizationService;
    }

    public async Task<IReadOnlyList<ExpressionContextSchemaNode>> GetHelperSchemaAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var liveDevices = await db.LogicalDevices
            .AsNoTracking()
            .Where(d => d.RetiredAtUtc == null)
            .Select(d => new { d.Id, d.FriendlyName })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var helpers = await db.Helpers
            .AsNoTracking()
            .OrderBy(h => h.Name)
            .ThenBy(h => h.Id)
            .Select(h => new HelperRow(h.Id, h.Name, h.DisplayName, h.Type, h.ResultType, h.AttachedToLogicalDeviceId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var lookup = new HelperNameLookup(
            liveDevices.Select(d => (d.Id, d.FriendlyName)),
            helpers.Select(h => (h.Id, h.Name, h.DeviceId)));

        var devices = await ReadDevicesAsync(userId, lookup, cancellationToken);
        return
        [
            new ExpressionContextSchemaNode("device", NamespaceNodeKind,
                [.. devices.Select(device => device.Node(NamespaceNodeKind, BuildPropertyNodes(device.Reading)))])
            {
                Description = "One canonical property of a device, addressed by its id or name and its capability key.",
            },
            new ExpressionContextSchemaNode("deviceRaw", NamespaceNodeKind,
                [.. devices.Select(device => device.Node("Json?", null))])
            {
                Description = "A device's raw vendor payload, JSON read through jsonPath or jsonPathText.",
            },
            new ExpressionContextSchemaNode("helper", NamespaceNodeKind, BuildHelperNodes(helpers, lookup, devices))
            {
                Description = "The current value of another helper. Circular references are refused on save.",
            },
            ClockExpressionSchema.Now,
        ];
    }

    private sealed record HelperRow(
        Guid Id, string Name, string DisplayName, HelperType Type, string? ResultType, Guid? DeviceId);

    private sealed record OfferedDevice(Guid Id, string Written, string Label, HelperDeviceReading Reading)
    {
        internal ExpressionContextSchemaNode Node(string type, IReadOnlyList<ExpressionContextSchemaNode>? children) =>
            new(Written, type, children) { Label = Label, Reference = Id.ToString("N") };
    }

    private async Task<IReadOnlyList<OfferedDevice>> ReadDevicesAsync(
        Guid userId,
        HelperNameLookup lookup,
        CancellationToken cancellationToken)
    {
        var accessible = await authorizationService
            .GetAccessibleDevicesFilterAsync(userId, cancellationToken)
            .ConfigureAwait(false);

        var devices = await db.LogicalDevices
            .AsNoTracking()
            .Where(accessible)
            .Where(d => d.RetiredAtUtc == null)
            .Include(d => d.Room)
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var labels = LabelsOf(devices);
        return
        [
            .. devices
                .Select(device => new OfferedDevice(
                    device.Id, WrittenName(lookup, device), labels[device.Id], HelperDeviceReading.Of(device)))
                .OrderBy(device => device.Label, StringComparer.Ordinal)
                .ThenBy(device => device.Id),
        ];
    }

    private static string WrittenName(HelperNameLookup lookup, LogicalDevice device) =>
        lookup.Find(new HelperReference.Device(device.FriendlyName)) is HelperTarget.Found found
        && found.Id == device.Id
        && HelperDeviceNamespaces.CanBeNamed(device.FriendlyName)
            ? device.FriendlyName
            : device.Id.ToString("N");

    private static Dictionary<Guid, string> LabelsOf(IReadOnlyCollection<LogicalDevice> devices)
    {
        var repeated = devices
            .GroupBy(d => d.FriendlyName, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        var labels = devices.ToDictionary(
            d => d.Id,
            d => repeated.Contains(d.FriendlyName) ? $"{d.FriendlyName} ({d.Room?.Name ?? "no room"})" : d.FriendlyName);
        foreach (var same in labels.GroupBy(label => label.Value, StringComparer.Ordinal).Where(group => group.Count() > 1).ToList())
        {
            foreach (var (id, label) in same)
                labels[id] = $"{label} #{id.ToString("N")[..4]}";
        }

        return labels;
    }

    private static List<ExpressionContextSchemaNode>? BuildPropertyNodes(HelperDeviceReading reading)
    {
        var nodes = reading.DeclaredKeys
            .Where(key => key.Count(c => c == '.') == 1)
            .Select(key => (Key: key, Term: PropertyTargets.TryResolveKey(key, out var entry) ? entry.Term : null))
            .Where(entry => entry.Term is not null)
            .GroupBy(entry => entry.Key[..entry.Key.IndexOf('.')], StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ExpressionContextSchemaNode(
                group.Key,
                NamespaceNodeKind,
                [.. group.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new ExpressionContextSchemaNode(entry.Key[(entry.Key.IndexOf('.') + 1)..], entry.Term!, null))]))
            .ToList();
        return nodes.Count == 0 ? null : nodes;
    }

    private static IReadOnlyList<ExpressionContextSchemaNode>? BuildHelperNodes(
        IReadOnlyList<HelperRow> helpers,
        HelperNameLookup lookup,
        IReadOnlyList<OfferedDevice> devices)
    {
        var deviceLabels = devices.ToDictionary(device => device.Id, device => device.Label);
        var nodes = new List<ExpressionContextSchemaNode>();
        foreach (var helper in helpers)
        {
            if (HelperTerms.Of(helper.Type, helper.ResultType) is not { } term)
                continue;

            var id = helper.Id.ToString("N");
            var (written, label) = helper.DeviceId switch
            {
                null => (lookup.Find(new HelperReference.Standalone(helper.Name)) is HelperTarget.Found found && found.Id == helper.Id
                    ? helper.Name
                    : id, helper.Name),
                { } owner when deviceLabels.TryGetValue(owner, out var deviceLabel) => (id, $"{deviceLabel} → {helper.Name}"),
                _ => (null, null),
            };
            if (written is not null)
                nodes.Add(new ExpressionContextSchemaNode(written, term, null)
                {
                    Description = helper.DisplayName,
                    Label = label,
                    Reference = id,
                });
        }

        return nodes.Count == 0 ? null : nodes;
    }
}
