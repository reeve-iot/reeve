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
        var readings = await ReadDevicesAsync(userId, cancellationToken);
        return
        [
            new ExpressionContextSchemaNode("device", NamespaceNodeKind, BuildDeviceNodes(readings))
            {
                Description = "One canonical property of a device, addressed by its display name and capability key.",
            },
            new ExpressionContextSchemaNode("deviceRaw", NamespaceNodeKind, BuildRawNodes(readings))
            {
                Description = "A device's raw vendor payload, JSON read through jsonPath or jsonPathText.",
            },
            new ExpressionContextSchemaNode("helper", NamespaceNodeKind, await BuildHelperNodesAsync(cancellationToken))
            {
                Description = "The current value of another helper. Circular references are refused on save.",
            },
            ClockExpressionSchema.Now,
        ];
    }

    private async Task<IReadOnlyDictionary<string, HelperDeviceReading>> ReadDevicesAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var accessible = await authorizationService
            .GetAccessibleDevicesFilterAsync(userId, cancellationToken)
            .ConfigureAwait(false);

        var uniqueLiveNames = await db.LogicalDevices
            .AsNoTracking()
            .Where(d => d.RetiredAtUtc == null)
            .GroupBy(d => d.FriendlyName)
            .Where(group => group.Count() == 1)
            .Select(group => group.Key)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var devices = await db.LogicalDevices
            .AsNoTracking()
            .Where(accessible)
            .Where(d => d.RetiredAtUtc == null && uniqueLiveNames.Contains(d.FriendlyName))
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .OrderBy(d => d.FriendlyName)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return HelperDeviceReading.ByLiveName(devices)
            .Where(reading => HelperDeviceNamespaces.CanBeNamed(reading.Key))
            .ToDictionary(StringComparer.Ordinal);
    }

    private static IReadOnlyList<ExpressionContextSchemaNode> BuildDeviceNodes(IReadOnlyDictionary<string, HelperDeviceReading> readings) =>
        [.. readings.OrderBy(device => device.Key, StringComparer.Ordinal).Select(device => new ExpressionContextSchemaNode(
            device.Key,
            NamespaceNodeKind,
            BuildPropertyNodes(device.Value)))];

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

    private static IReadOnlyList<ExpressionContextSchemaNode> BuildRawNodes(IReadOnlyDictionary<string, HelperDeviceReading> readings) =>
        [.. readings.Keys.Order(StringComparer.Ordinal).Select(name => new ExpressionContextSchemaNode(name, "Json?", null))];

    private async Task<IReadOnlyList<ExpressionContextSchemaNode>?> BuildHelperNodesAsync(
        CancellationToken cancellationToken)
    {
        var helpers = await db.Helpers
            .AsNoTracking()
            .Where(h => h.AttachedToLogicalDeviceId == null)
            .OrderBy(h => h.Name)
            .Select(h => new { h.Name, h.DisplayName, h.Type, h.ResultType })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var nodes = helpers
            .GroupBy(h => h.Name, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .Select(g => g.Single())
            .Select(h => (h.Name, h.DisplayName, Term: TermOf(h.Type, h.ResultType)))
            .Where(h => h.Term is not null)
            .Select(h => new ExpressionContextSchemaNode(h.Name, h.Term!, null)
            {
                Description = h.DisplayName,
            })
            .ToList();
        return nodes.Count == 0 ? null : nodes;
    }

    private static string? TermOf(HelperType type, string? resultType) => HelperTerms.Of(type, resultType);
}
