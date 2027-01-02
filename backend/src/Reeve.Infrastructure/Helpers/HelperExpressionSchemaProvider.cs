using System.Security.Claims;
using Reeve.Application.Automations;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperExpressionSchemaProvider : IHelperExpressionSchemaProvider
{
    private const string NamespaceNodeKind = "namespace";
    private const string HelperRoot = "helper";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authorizationService;
    private readonly ICurrentUserAccessor currentUserAccessor;
    private readonly IConfigView<DeviceState> deviceState;
    private readonly IConfigView<HelperState> helperState;

    public HelperExpressionSchemaProvider(
        ReeveDbContext db,
        IAuthorizationService authorizationService,
        ICurrentUserAccessor currentUserAccessor,
        IConfigView<DeviceState> deviceState,
        IConfigView<HelperState> helperState)
    {
        this.db = db;
        this.authorizationService = authorizationService;
        this.currentUserAccessor = currentUserAccessor;
        this.deviceState = deviceState;
        this.helperState = helperState;
    }

    public async Task<ExpressionContextSchemaNode> GetWorkflowHelperSchemaAsync(
        Guid userId,
        CancellationToken cancellationToken) =>
        (await GetHelperSchemaAsync(userId, cancellationToken)).Single(root => root.Name == HelperRoot) with
        {
            Description = null,
        };

    public async Task<IReadOnlyList<ExpressionContextSchemaNode>> GetHelperSchemaAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var liveDevices = deviceState.Current.Devices.Values.Where(d => d.RetiredAtUtc is null).ToList();
        var helpers = helperState.Current.Helpers.Values
            .OrderBy(h => h.Name, StringComparer.Ordinal)
            .ThenBy(h => h.Id)
            .Select(h => new OfferedHelper(h.Id, h.Name, h.DisplayName, h.Type, h.ResultType, h.AttachedDeviceId))
            .ToList();
        var lookup = new HelperNameLookup(
            liveDevices.Select(d => d.Id),
            helpers.Select(h => (h.Id, h.Name, h.DeviceId)));
        var bearers = liveDevices.ToLookup(d => d.FriendlyName, d => d.Id, StringComparer.Ordinal);

        var offered = await ReadDevicesAsync(userId, bearers, cancellationToken);
        return
        [
            new ExpressionContextSchemaNode("device", NamespaceNodeKind,
                [.. offered.Select(device => device.Node(NamespaceNodeKind, BuildPropertyNodes(device.Reading)))])
            {
                Description = "One canonical property of a device, addressed by its id or name and its capability key.",
            },
            new ExpressionContextSchemaNode("deviceRaw", NamespaceNodeKind,
                [.. offered.Select(device => device.Node("Json?", null))])
            {
                Description = "A device's raw vendor payload, JSON read through jsonPath or jsonPathText.",
            },
            new ExpressionContextSchemaNode(HelperRoot, NamespaceNodeKind, BuildHelperNodes(helpers, lookup, offered))
            {
                Description = "The current value of another helper. Circular references are refused on save.",
            },
            ClockExpressionSchema.Now,
        ];
    }

    private sealed record OfferedHelper(
        Guid Id, string Name, string DisplayName, HelperType Type, string? ResultType, Guid? DeviceId);

    private sealed record OfferedDevice(Guid Id, string Written, string Label, string? Room, HelperDeviceReading Reading)
    {
        internal ExpressionContextSchemaNode Node(string type, IReadOnlyList<ExpressionContextSchemaNode>? children) =>
            new(Written, type, children) { Label = Label, Reference = Id.ToString("N"), Description = Room };
    }

    private async Task<IReadOnlyList<OfferedDevice>> ReadDevicesAsync(
        Guid userId,
        ILookup<string, Guid> bearers,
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
        devices = await WithinTokenScopeAsync(devices, cancellationToken).ConfigureAwait(false);

        var labels = LabelsOf(devices);
        return
        [
            .. devices
                .Select(device => new OfferedDevice(
                    device.Id, WrittenName(bearers, device), labels[device.Id], device.Room?.Name, HelperDeviceReading.Of(device)))
                .OrderBy(device => device.Label, StringComparer.Ordinal)
                .ThenBy(device => device.Id),
        ];
    }

    private async Task<List<LogicalDevice>> WithinTokenScopeAsync(List<LogicalDevice> devices, CancellationToken cancellationToken)
    {
        if (currentUserAccessor.Principal is not { } principal)
            return devices;

        var allowed = await authorizationService
            .FilterDevicesWithinPatScopeAsync(principal, [.. devices.Select(d => d.Id)], cancellationToken)
            .ConfigureAwait(false);
        return [.. devices.Where(d => allowed.Contains(d.Id))];
    }

    private static string WrittenName(ILookup<string, Guid> bearers, LogicalDevice device) =>
        bearers[device.FriendlyName].Count() == 1
        && HelperIdSegment.Of(device.FriendlyName) is null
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

    private static string WithRoom(string displayName, string? room) =>
        room is null ? displayName : $"{displayName} — {room}";

    private static IReadOnlyList<ExpressionContextSchemaNode>? BuildHelperNodes(
        IReadOnlyList<OfferedHelper> helpers,
        HelperNameLookup lookup,
        IReadOnlyList<OfferedDevice> devices)
    {
        var owners = devices.ToDictionary(device => device.Id);
        var nodes = new List<ExpressionContextSchemaNode>();
        foreach (var helper in helpers)
        {
            if (HelperTerms.Of(helper.Type, helper.ResultType) is not { } term)
                continue;

            var id = helper.Id.ToString("N");
            var (written, label, description) = helper.DeviceId switch
            {
                null => lookup.Find(new HelperReference.Helper(helper.Name)) is HelperTarget.Found found && found.Id == helper.Id
                    ? (helper.Name, helper.Name, helper.DisplayName)
                    : (id, helper.Name, helper.DisplayName),
                { } ownerId when owners.TryGetValue(ownerId, out var owner) =>
                    (id, $"{owner.Label} → {helper.Name}", WithRoom(helper.DisplayName, owner.Room)),
                _ => ((string?)null, (string?)null, helper.DisplayName),
            };
            if (written is not null)
                nodes.Add(new ExpressionContextSchemaNode(written, term, null)
                {
                    Description = description,
                    Label = label,
                    Reference = id,
                });
        }

        return nodes.Count == 0 ? null : nodes;
    }
}
