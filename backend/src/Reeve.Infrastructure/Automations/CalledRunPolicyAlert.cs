using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Automations;

public sealed class CalledRunPolicyAlert(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    EfAlertRegistry alerts,
    ISystemClock clock) : IFollow<WorkflowFactsChanged>
{
    public const string Kind = "workflow.called_run_policy";

    private const int NamesShown = 5;
    private const string CallMayBePresent = "%SubWorkflow%";

    Task IFollow<WorkflowFactsChanged>.HandleAsync(WorkflowFactsChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(ct);

    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        var callers = await FindCallersAsync(cancellationToken).ConfigureAwait(false);
        await AggregateAlert.SettleAsync(db, alerts, Kind, callers.Count == 0 ? null : RequestFor(callers), clock.UtcNow, cancellationToken)
            .ConfigureAwait(false);
    }

    private AlertRaiseRequest RequestFor(IReadOnlyList<Caller> callers)
    {
        var kind = AlertKindCatalog.All[Kind];
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            ["n"] = callers.Count.ToString(CultureInfo.InvariantCulture),
            ["names"] = Names(callers),
        });
        var metadata = JsonSerializer.Serialize(new { ids = callers.Select(caller => caller.Id).Order() });
        return new AlertRaiseRequest(AggregateAlert.Fingerprint(Kind), kind.Severity!.Value,
            new AlertPayload(message, null, null, kind.DocumentationPath, metadata), clock.UtcNow);
    }

    private static string Names(IReadOnlyList<Caller> callers)
    {
        var shown = string.Join(", ", callers.Take(NamesShown).Select(caller => $"'{caller.Name}'"));
        return callers.Count > NamesShown ? $"{shown} and {callers.Count - NamesShown} more" : shown;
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
}
