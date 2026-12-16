using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Automations;

public sealed partial class ScriptPluginAlert(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IDeploymentCapabilities capabilities,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    ISystemClock clock,
    ILogger<ScriptPluginAlert> logger)
{
    public const string Kind = "workflow.script_plugin_missing";

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[Kind];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?>());
        var open = (await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Fingerprint == fingerprint.Hash);
        var holding = await CountHoldersAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;

        if (holding == 0)
        {
            if (open is not null)
                await alerts.ClearAsync(open.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (open is not null && CountOf(open.MetadataJson) == holding)
            return;

        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { ["n"] = holding.ToString(CultureInfo.InvariantCulture) });
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, kind.Severity!.Value,
            new AlertPayload(message, null, null, kind.DocumentationPath, JsonSerializer.Serialize(new { n = holding })), now),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        LogScriptPluginAlertRaised(logger, Kind, holding);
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

    private static int? CountOf(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("n", out var n) && n.TryGetInt32(out var value) ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Raised {Kind}: {Count} workflows hold the C# Script block and the plugin csharp-script is not installed.")]
    private static partial void LogScriptPluginAlertRaised(ILogger logger, string kind, int count);
}
