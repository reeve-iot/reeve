using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Workloads.Update;

public enum WorkloadAutoUpdateParkOutcome
{
    Parked = 0,
    AlreadyParked = 1,
    NoSubscription = 2,
}

public interface IWorkloadAutoUpdateParkStore
{
    Task<WorkloadAutoUpdateParkOutcome> ParkAsync(
        string pluginTypeId, string candidateVersion, IReadOnlyList<DeploymentParkReason> reasons,
        CancellationToken cancellationToken);

    Task<WorkloadUpdateParkedResponse?> GetParkedAsync(Guid pluginInstanceId, CancellationToken cancellationToken);
}

public sealed class WorkloadAutoUpdateParkStore(ReeveDbContext db, ISystemClock clock) : IWorkloadAutoUpdateParkStore
{
    public async Task<WorkloadAutoUpdateParkOutcome> ParkAsync(
        string pluginTypeId, string candidateVersion, IReadOnlyList<DeploymentParkReason> reasons,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateVersion);
        ArgumentNullException.ThrowIfNull(reasons);

        var subscription = await Subscriptions(pluginTypeId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (subscription is null)
        {
            return WorkloadAutoUpdateParkOutcome.NoSubscription;
        }

        var reasonsJson = SerializeReasons(reasons);
        if (string.Equals(subscription.PendingApprovalVersion, candidateVersion.Trim(), StringComparison.Ordinal))
        {
            if (!string.Equals(subscription.PendingApprovalAnomaliesJson, reasonsJson, StringComparison.Ordinal))
            {
                subscription.SetPendingApproval(candidateVersion, reasonsJson, subscription.PendingApprovalDetectedUtc ?? clock.UtcNow);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            return WorkloadAutoUpdateParkOutcome.AlreadyParked;
        }

        subscription.SetPendingApproval(candidateVersion, reasonsJson, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return WorkloadAutoUpdateParkOutcome.Parked;
    }

    public async Task<WorkloadUpdateParkedResponse?> GetParkedAsync(
        Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        var pluginTypeId = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == pluginInstanceId)
            .Select(instance => instance.PluginTypeId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(pluginTypeId))
        {
            return null;
        }

        var row = await Subscriptions(pluginTypeId).AsNoTracking()
            .Where(subscription => subscription.PendingApprovalVersion != null
                                   && subscription.PendingApprovalDetectedUtc != null)
            .Select(subscription => new
            {
                subscription.PendingApprovalVersion,
                subscription.PendingApprovalAnomaliesJson,
                subscription.PendingApprovalDetectedUtc,
            })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null || string.IsNullOrWhiteSpace(row.PendingApprovalVersion) || row.PendingApprovalDetectedUtc is null)
        {
            return null;
        }

        var grants = await db.PluginGrants.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var precedence = DeploymentGrantPrecedence.Order(grants, pluginTypeId);
        var installedVersion = precedence.Count > 0 ? precedence[0].InstalledVersion : null;
        if (IsSuperseded(row.PendingApprovalVersion, installedVersion))
        {
            return null;
        }

        return new WorkloadUpdateParkedResponse
        {
            ModuleInstanceId = pluginInstanceId,
            PendingApprovalVersion = row.PendingApprovalVersion,
            ParkReasons = ParseCodes(row.PendingApprovalAnomaliesJson),
            DetectedAtUtc = row.PendingApprovalDetectedUtc.Value,
        };
    }

    internal static bool IsSuperseded(string parkedVersion, string? installedVersion)
        => AutoUpdateMatcher.TryParse(parkedVersion, out var parked)
           && AutoUpdateMatcher.TryParse(installedVersion, out var installed)
           && AutoUpdateMatcher.Compare(parked, installed) <= 0;

    internal static string Code(DeploymentParkReasonKind kind) => kind switch
    {
        DeploymentParkReasonKind.SecurityEscalation => "workload_security_escalation",
        DeploymentParkReasonKind.ProtocolFloorRaise => "workload_protocol_floor_raise",
        DeploymentParkReasonKind.UnparseableProtocol => "workload_unparseable_protocol",
        DeploymentParkReasonKind.NewRequiredParameters => "workload_new_required_parameters",
        DeploymentParkReasonKind.WorkloadAdded => "workload_added",
        DeploymentParkReasonKind.ApiSchemaChange => "workload_api_schema_change",
        DeploymentParkReasonKind.UnparseableApiSchema => "workload_unparseable_api_schema",
        _ => "workload_permit",
    };

    internal static string SerializeReasons(IReadOnlyList<DeploymentParkReason> reasons)
        => JsonSerializer.Serialize(reasons.Select(reason => new
        {
            Code = Code(reason.Kind),
            Severity = reason.Axis == DeploymentPermitAxis.Feasibility || reason.Kind == DeploymentParkReasonKind.SecurityEscalation
                ? PluginAnomalySeverity.Critical
                : PluginAnomalySeverity.Warning,
            Previous = (string?)null,
            Candidate = reason.Detail,
        }));

    internal static IReadOnlyList<string> ParseCodes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return doc.RootElement.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("Code", out var code)
                    ? code.GetString()
                    : e.ValueKind == JsonValueKind.String ? e.GetString() : null)
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Select(code => code!)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private IQueryable<PluginAutoUpdateSubscription> Subscriptions(string pluginTypeId)
    {
        var key = pluginTypeId.Trim().ToLowerInvariant();
        return db.PluginAutoUpdateSubscriptions.Where(row => row.PluginTypeId.Trim().ToLower() == key);
    }
}
