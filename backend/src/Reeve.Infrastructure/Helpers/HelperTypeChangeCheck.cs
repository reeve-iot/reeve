#pragma warning disable RWMACHINE001
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Helpers;

internal sealed record HelperTypeChangeFacts(
    IReadOnlyList<DependentVersionFacts> Versions, IReadOnlyList<string> UnreadableRows, IReadOnlyList<ComparingTriggerFacts> Triggers);

internal static class HelperTypeChangeCheck
{
    private const string SetHelperValue = "SetHelperValue";
    private const string IncrementHelper = "IncrementHelper";
    private const string HelperIdField = "HelperId";
    private const string WaitForTrigger = "WaitForTrigger";
    private const string TriggerIdsField = "TriggerIds";
    private const string StateChangeTriggerType = "StateChange";
    private const int ChunkSize = 50;

    private sealed record Compiled(
        Guid VersionId, Guid WorkflowId, string WorkflowName, int VersionNumber,
        bool Reads, bool Sets, bool Increments, bool Waits, IReadOnlyList<string> Diagnostics, bool Unanswered);

    private sealed class NodeFacts
    {
        public bool Sets { get; set; }

        public bool Increments { get; set; }

        public bool Waits { get; set; }
    }

    public static async Task<HelperTypeChangeFacts> GatherAsync(
        IServiceProvider services, Guid helperId, HelperTermProposal proposal, CancellationToken cancellationToken)
    {
        var compiler = services.GetService<WorkflowCompilationService>()
            ?? throw new InvalidOperationException("No compilation service is registered, so the workflows that read a helper cannot be checked.");
        var db = services.GetRequiredService<WorkflowDbContext>();

        var unreadable = new List<string>();
        var triggers = await ComparingTriggersAsync(services.GetRequiredService<ReeveDbContext>(), helperId, unreadable, cancellationToken)
            .ConfigureAwait(false);
        var comparing = triggers.Select(t => t.TriggerId).ToHashSet();

        var heads = await db.Workflows.AsNoTracking()
            .Select(w => new { w.CurrentVersionId, w.DraftVersionId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var current = heads.Where(h => h.CurrentVersionId.HasValue).Select(h => h.CurrentVersionId!.Value).ToHashSet();
        var draft = heads.Where(h => h.DraftVersionId.HasValue).Select(h => h.DraftVersionId!.Value).ToHashSet();

        var compiled = await CompileAsync(compiler, db, current.Concat(draft).Distinct().ToList(), helperId, comparing, proposal, cancellationToken)
            .ConfigureAwait(false);

        var runs = await UnfinishedRunsAsync(db, unreadable, cancellationToken).ConfigureAwait(false);
        await AddMachineRunsAsync(services.GetRequiredService<IMachineRunStore>(), db, runs, cancellationToken).ConfigureAwait(false);
        var suspensions = await ParkedSuspensionsAsync(db, unreadable, cancellationToken).ConfigureAwait(false);
        var known = compiled.Select(c => c.VersionId).ToHashSet();
        var more = await CompileAsync(
            compiler, db, runs.Keys.Concat(suspensions.Keys).Where(id => !known.Contains(id)).Distinct().ToList(), helperId, comparing, proposal, cancellationToken)
            .ConfigureAwait(false);

        var versions = compiled.Concat(more).Select(c => new DependentVersionFacts(
            c.VersionId, c.WorkflowId, c.WorkflowName, c.VersionNumber,
            current.Contains(c.VersionId), draft.Contains(c.VersionId),
            ReadsHelper: c.Reads, WritesHelper: c.Sets, c.Diagnostics, c.Unanswered,
            runs.GetValueOrDefault(c.VersionId), suspensions.GetValueOrDefault(c.VersionId),
            IncrementsHelper: c.Increments, WaitsOnComparingTrigger: c.Waits)).ToList();
        return new HelperTypeChangeFacts(versions, unreadable, triggers);
    }

    private static async Task<List<Compiled>> CompileAsync(
        WorkflowCompilationService compiler, WorkflowDbContext db, IReadOnlyList<Guid> ids, Guid helperId,
        IReadOnlySet<Guid> comparingTriggers, HelperTermProposal proposal, CancellationToken cancellationToken)
    {
        var result = new List<Compiled>();
        foreach (var chunk in ids.Chunk(ChunkSize))
        {
            var versions = await db.WorkflowVersions.AsNoTracking()
                .Where(v => chunk.Contains(v.Id))
                .Select(v => new
                {
                    v.Id,
                    v.WorkflowId,
                    WorkflowName = v.Workflow.Name,
                    v.VersionNumber,
                    v.DefinitionJson,
                    v.InputParametersJson,
                    v.OutputParametersJson,
                })
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            foreach (var version in versions)
            {
                proposal.TakeAsked();
                IReadOnlyList<string> diagnostics = [];
                var unanswered = false;
                try
                {
                    var answer = await compiler.CheckAsync(
                        version.DefinitionJson, version.InputParametersJson, version.OutputParametersJson, cancellationToken)
                        .ConfigureAwait(false);
                    diagnostics = [.. answer.Diagnostics.Select(d => $"{d.RuleId}: {d.Message}")];
                }
                catch (CompilationFaultException)
                {
                    unanswered = true;
                }

                var nodes = NodesOf(version.DefinitionJson, helperId, comparingTriggers);
                result.Add(new Compiled(
                    version.Id, version.WorkflowId, version.WorkflowName, version.VersionNumber,
                    proposal.TakeAsked(), nodes.Sets, nodes.Increments, nodes.Waits, diagnostics, unanswered));
            }
        }

        return result;
    }

    private static async Task<List<ComparingTriggerFacts>> ComparingTriggersAsync(
        ReeveDbContext db, Guid helperId, List<string> unreadable, CancellationToken cancellationToken)
    {
        var typeId = StateChangeTriggerType.ToLowerInvariant();
        var rows = await db.AutomationTriggers.AsNoTracking()
            .Where(t => t.TriggerTypeId.ToLower() == typeId)
            .Select(t => new { t.Id, t.ConfigurationJson, Automation = t.Automation.Name })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var found = new List<ComparingTriggerFacts>();
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.ConfigurationJson))
                continue;
            try
            {
                using var document = JsonDocument.Parse(row.ConfigurationJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !Guid.TryParse(TextOf(document.RootElement, "helperId"), out var watched)
                    || watched != helperId)
                    continue;
                if (!string.IsNullOrEmpty(TextOf(document.RootElement, "fromValue")) || !string.IsNullOrEmpty(TextOf(document.RootElement, "toValue")))
                    found.Add(new ComparingTriggerFacts(row.Id, row.Automation));
            }
            catch (JsonException)
            {
                unreadable.Add($"trigger {row.Id} of automation {row.Automation}");
            }
        }

        return found;
    }

    private static string? TextOf(JsonElement config, string key) =>
        !config.TryGetProperty(key, out var value) ? null : value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetRawText(),
        };

    private static async Task<Dictionary<Guid, int>> UnfinishedRunsAsync(
        WorkflowDbContext db, List<string> unreadable, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, int>();
        var states = await db.WorkflowExecutionStates.AsNoTracking()
            .Where(s => s.Status != nameof(WorkflowExecutionStateStatus.Completed)
                        && s.Status != nameof(WorkflowExecutionStateStatus.Failed)
                        && s.Status != nameof(WorkflowExecutionStateStatus.Cancelled))
            .Select(s => new { s.ExecutionId, s.WorkflowId, s.WorkflowVersion, s.PinnedVersionsJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (states.Count == 0)
            return counts;

        var workflowIds = states.Select(s => s.WorkflowId).Distinct().ToList();
        var numbered = (await db.WorkflowVersions.AsNoTracking()
                .Where(v => workflowIds.Contains(v.WorkflowId))
                .Select(v => new { v.Id, v.WorkflowId, v.VersionNumber })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(v => (v.WorkflowId, v.VersionNumber), v => v.Id);

        foreach (var state in states)
        {
            var named = new HashSet<Guid>();
            try
            {
                named.UnionWith(Manifest(state.PinnedVersionsJson));
            }
            catch (JsonException)
            {
                unreadable.Add($"run {state.ExecutionId}");
            }

            if (numbered.TryGetValue((state.WorkflowId, state.WorkflowVersion), out var root))
                named.Add(root);
            foreach (var id in named)
                counts[id] = counts.GetValueOrDefault(id) + 1;
        }

        return counts;
    }

    private static async Task AddMachineRunsAsync(
        IMachineRunStore machineRuns, WorkflowDbContext db, Dictionary<Guid, int> counts, CancellationToken cancellationToken)
    {
        var workflowIds = await db.Workflows.AsNoTracking().Select(w => w.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var pin in await machineRuns.FindPinnedAsync(null, workflowIds, cancellationToken).ConfigureAwait(false))
            counts[pin.VersionId] = counts.GetValueOrDefault(pin.VersionId) + 1;
    }

    private static async Task<Dictionary<Guid, int>> ParkedSuspensionsAsync(
        WorkflowDbContext db, List<string> unreadable, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, int>();
        var parked = await db.WorkflowSuspensions.AsNoTracking()
            .Where(s => s.Status == WorkflowSuspensionStatus.Suspended)
            .Select(s => new { s.Id, Root = s.ExecutionLog.WorkflowVersionId, s.StatePayloadJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var row in parked)
        {
            var named = new HashSet<Guid> { row.Root };
            try
            {
                var payload = JsonSerializer.Deserialize<WorkflowSuspensionStatePayload>(row.StatePayloadJson, WorkflowGraphHelpers.JsonOptions);
                named.UnionWith(Manifest(payload?.PinnedVersionsJson));
            }
            catch (JsonException)
            {
                unreadable.Add($"suspension {row.Id}");
            }

            foreach (var id in named)
                counts[id] = counts.GetValueOrDefault(id) + 1;
        }

        return counts;
    }

    private static IEnumerable<Guid> Manifest(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(json, WorkflowGraphHelpers.JsonOptions)?.Values.AsEnumerable() ?? [];

    private static NodeFacts NodesOf(string? definitionJson, Guid helperId, IReadOnlySet<Guid> comparingTriggers)
    {
        var found = new NodeFacts();
        if (string.IsNullOrWhiteSpace(definitionJson))
            return found;
        WorkflowDefinition? definition;
        try
        {
            definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions);
        }
        catch (JsonException)
        {
            return found;
        }

        if (definition is not null)
            Scan(definition, helperId, comparingTriggers, found);
        return found;
    }

    private static void Scan(WorkflowDefinition canvas, Guid helperId, IReadOnlySet<Guid> comparingTriggers, NodeFacts found)
    {
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null)
                continue;
            if (node.Config is { } config)
                ScanConfig(node.BlockTypeId, config, helperId, comparingTriggers, found);

            foreach (var sub in (node.SubCanvases ?? []).Values)
                if (sub is not null)
                    Scan(sub, helperId, comparingTriggers, found);
        }
    }

    private static void ScanConfig(
        string? blockTypeId, IReadOnlyDictionary<string, JsonElement> config, Guid helperId,
        IReadOnlySet<Guid> comparingTriggers, NodeFacts found)
    {
        if (config.TryGetValue(HelperIdField, out var value)
            && value.ValueKind == JsonValueKind.String
            && Guid.TryParse(value.GetString(), out var named)
            && named == helperId)
        {
            if (string.Equals(blockTypeId, SetHelperValue, StringComparison.OrdinalIgnoreCase))
                found.Sets = true;
            else if (string.Equals(blockTypeId, IncrementHelper, StringComparison.OrdinalIgnoreCase))
                found.Increments = true;
        }

        if (comparingTriggers.Count > 0
            && string.Equals(blockTypeId, WaitForTrigger, StringComparison.OrdinalIgnoreCase)
            && config.TryGetValue(TriggerIdsField, out var ids)
            && ids.ValueKind == JsonValueKind.String
            && (ids.GetString() ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(id => Guid.TryParse(id, out var waited) && comparingTriggers.Contains(waited)))
            found.Waits = true;
    }
}
