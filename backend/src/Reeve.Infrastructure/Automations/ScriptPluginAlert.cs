using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Automations;

public sealed class ScriptPluginAlert(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IDeploymentCapabilities capabilities,
    EfAlertRegistry alerts,
    ISystemClock clock) : IFollow<PluginTypeChanged>, IFollow<WorkflowFactsChanged>
{
    public const string Kind = "workflow.script_plugin_missing";

    Task IFollow<PluginTypeChanged>.HandleAsync(PluginTypeChanged happened, IEventContext context, CancellationToken ct) =>
        string.Equals(happened.TypeId, WorkflowScriptingSwitch.ScriptPluginTypeId, StringComparison.Ordinal)
            ? SettleAsync(ct)
            : Task.CompletedTask;

    Task IFollow<WorkflowFactsChanged>.HandleAsync(WorkflowFactsChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(ct);

    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        var holding = await CountHoldersAsync(cancellationToken).ConfigureAwait(false);
        await AggregateAlert.SettleAsync(db, alerts, Kind, holding == 0 ? null : RequestFor(holding), clock.UtcNow, cancellationToken)
            .ConfigureAwait(false);
    }

    private AlertRaiseRequest RequestFor(int holding)
    {
        var kind = AlertKindCatalog.All[Kind];
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { ["n"] = holding.ToString(CultureInfo.InvariantCulture) });
        return new AlertRaiseRequest(AggregateAlert.Fingerprint(Kind), kind.Severity!.Value,
            new AlertPayload(message, null, null, kind.DocumentationPath, JsonSerializer.Serialize(new { n = holding })), clock.UtcNow);
    }

    private async Task<int> CountHoldersAsync(CancellationToken cancellationToken)
    {
        if (!capabilities.IsOn(CapabilitySwitches.CSharpScripting))
            return 0;

        var installed = await db.PluginInstallations.AsNoTracking()
            .AnyAsync(installation => installation.PluginTypeId == WorkflowScriptingSwitch.ScriptPluginTypeId, cancellationToken)
            .ConfigureAwait(false);
        if (installed)
            return 0;

        var candidates = await (from workflow in workflowDb.Workflows.AsNoTracking()
                join version in workflowDb.WorkflowVersions.AsNoTracking() on workflow.Id equals version.WorkflowId
                where workflow.CurrentVersionId == version.Id
                    && EF.Functions.ILike(PostgresJsonFunctions.ToText(version.DefinitionJson), WorkflowScriptingSwitch.MayHoldPattern)
                select version.DefinitionJson)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return candidates.Count(WorkflowScriptingSwitch.Holds);
    }
}
