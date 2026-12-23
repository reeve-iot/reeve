#pragma warning disable RWMACHINE001
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Automations;

public sealed partial class CalledRunPolicyAlert(
    WorkflowDbContext workflowDb,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    ISystemClock clock,
    ILogger<CalledRunPolicyAlert> logger)
{
    public const string Kind = "workflow.called_run_policy";

    private const int NamesShown = 5;
    private const string CallMayBePresent = "%SubWorkflow%";

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[Kind];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?>());
        var open = (await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Fingerprint == fingerprint.Hash);
        var callers = await FindCallersAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;

        if (callers.Count == 0)
        {
            if (open is not null)
                await alerts.ClearAsync(open.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        var metadata = JsonSerializer.Serialize(new { ids = callers.Select(caller => caller.Id).Order() });
        if (open is not null && SameSet(open.MetadataJson, callers))
            return;

        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            ["n"] = callers.Count.ToString(CultureInfo.InvariantCulture),
            ["names"] = Names(callers),
        });
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, kind.Severity!.Value,
            new AlertPayload(message, null, null, kind.DocumentationPath, metadata), now),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        LogRaised(logger, Kind, callers.Count);
    }

    private static string Names(IReadOnlyList<Caller> callers)
    {
        var shown = string.Join(", ", callers.Take(NamesShown).Select(caller => $"'{caller.Name}'"));
        return callers.Count > NamesShown ? $"{shown} and {callers.Count - NamesShown} more" : shown;
    }

    private static bool SameSet(string? metadataJson, IReadOnlyList<Caller> callers)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("ids", out var ids)
                && ids.ValueKind == JsonValueKind.Array
                && ids.EnumerateArray().Select(id => id.GetString()).SequenceEqual(
                    callers.Select(caller => caller.Id).Order().Select(id => id.ToString()), StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<Caller>> FindCallersAsync(CancellationToken cancellationToken)
    {
        var withPolicy = await workflowDb.Workflows.AsNoTracking()
            .Where(workflow => workflow.ExecutionTimeoutSeconds != null || workflow.RetryPolicyJson != null)
            .Select(workflow => new { workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (!withPolicy.Any(workflow => Refuses(workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson)))
            return [];

        var candidates = await (from workflow in workflowDb.Workflows.AsNoTracking()
                join version in workflowDb.WorkflowVersions.AsNoTracking() on workflow.Id equals version.WorkflowId
                where workflow.CurrentVersionId == version.Id
                    && EF.Functions.ILike(PostgresJsonFunctions.ToText(version.DefinitionJson), CallMayBePresent)
                orderby workflow.Name, workflow.Id
                select new { workflow.Id, workflow.Name, version.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var callers = new List<Caller>();
        foreach (var candidate in candidates)
        {
            if (JsonSerializer.Deserialize<WorkflowDefinition>(candidate.DefinitionJson, WorkflowGraphHelpers.JsonOptions) is { } definition
                && (await CalledRunPolicies.FindAsync(workflowDb, candidate.Id, definition, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                callers.Add(new Caller(candidate.Id, candidate.Name));
            }
        }

        return callers;
    }

    private static bool Refuses(int? executionTimeoutSeconds, string? retryPolicyJson) =>
        executionTimeoutSeconds > 0
        || WorkflowRunAttempt.AttemptsAllowed(
            WorkflowRunAttempt.ParseRetryPolicy(retryPolicyJson, WorkflowGraphHelpers.JsonOptions, NullLogger.Instance)) > 1;

    private sealed record Caller(Guid Id, string Name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Raised {Kind}: {Count} workflows call a workflow with its own execution timeout or retry policy and do not start.")]
    private static partial void LogRaised(ILogger logger, string kind, int count);
}
