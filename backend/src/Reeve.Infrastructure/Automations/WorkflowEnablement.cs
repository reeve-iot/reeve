using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations;

internal static class WorkflowEnabledPolicy
{
    internal const bool WhenNoRow = true;

    internal const bool WhenUnreadable = true;

    internal static bool Resolve(bool? stored) => stored ?? WhenNoRow;

    internal static bool Resolve(IReadOnlyDictionary<Guid, bool> stored, Guid workflowId) =>
        Resolve(stored.TryGetValue(workflowId, out var value) ? value : null);

    internal static async Task<bool?> FindAsync(ReeveDbContext db, Guid workflowId, CancellationToken cancellationToken) =>
        await db.WorkflowEnabledStates.AsNoTracking()
            .Where(state => state.WorkflowId == workflowId)
            .Select(state => (bool?)state.IsEnabled)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
}

internal interface IWorkflowEnabledStates
{
    Task<bool?> FindAsync(Guid workflowId, CancellationToken cancellationToken);
}

internal sealed class EfWorkflowEnabledStates(ReeveDbContext db) : IWorkflowEnabledStates
{
    public Task<bool?> FindAsync(Guid workflowId, CancellationToken cancellationToken) =>
        WorkflowEnabledPolicy.FindAsync(db, workflowId, cancellationToken);
}

public interface IWorkflowEnabledGate
{
    Task<bool> IsEnabledAsync(Guid workflowId, CancellationToken cancellationToken);
}

internal sealed class ReeveWorkflowStartAdmission(
    IWorkflowEnabledGate gate, IWorkflowScriptingStartGate scripting, IRetiringBlocksStartGate retiring) : IWorkflowStartAdmission
{
    internal const string SwitchedOffCode = "workflow-disabled";

    public async ValueTask<WorkflowStartDecision> DecideAsync(WorkflowStartRequest request, CancellationToken cancellationToken)
    {
        if (!await gate.IsEnabledAsync(request.WorkflowId, cancellationToken).ConfigureAwait(false))
            return WorkflowStartDecision.Refuse(SwitchedOffCode, $"Workflow '{request.WorkflowId}' is switched off.");
        switch (await scripting.JudgeAsync(request.VersionId, cancellationToken).ConfigureAwait(false))
        {
            case ScriptBlockStart.SwitchedOff:
                return WorkflowStartDecision.Refuse(
                    WorkflowScriptingSwitch.RefusedStartCode,
                    WorkflowScriptingSwitch.Refusal($"Workflow '{request.WorkflowId}' holds a C# script block, or calls a workflow that does, and was not started.").Message);
            case ScriptBlockStart.PluginMissing:
                return WorkflowStartDecision.Refuse(
                    WorkflowScriptingSwitch.PluginMissingStartCode,
                    WorkflowScriptingSwitch.PluginMissing($"Workflow '{request.WorkflowId}' holds a C# script block, or calls a workflow that does, and was not started"));
        }

        if (request.Kind is WorkflowStartKind.Manual or WorkflowStartKind.Trigger
            && await retiring.RetiringPluginReachedAsync(request.VersionId, cancellationToken).ConfigureAwait(false) is { } pluginTypeId)
            return WorkflowStartDecision.Refuse(
                Plugins.NativeBlockRetirements.RefusedStartCode,
                $"Workflow '{request.WorkflowId}' uses a block of plugin '{pluginTypeId}', or calls a workflow that does, and was not started: the plugin was uninstalled.");
        return WorkflowStartDecision.Admit;
    }
}

internal interface IRetiringBlocksStartGate
{
    Task<string?> RetiringPluginReachedAsync(Guid versionId, CancellationToken cancellationToken);
}

internal sealed class RetiringBlocksStartGate(IServiceScopeFactory scopes, Plugins.NativeBlockRetirements retirements) : IRetiringBlocksStartGate
{
    private readonly WorkflowVersionBlockWalk walk = new();

    public async Task<string?> RetiringPluginReachedAsync(Guid versionId, CancellationToken cancellationToken)
    {
        if (!retirements.AnyRetiring) return null;
        await using var scope = scopes.CreateAsyncScope();
        var workflowDb = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var reach = await walk.FindAsync(workflowDb, versionId, id => retirements.RetiringOwnerOf(id) is not null, cancellationToken)
            .ConfigureAwait(false);
        return reach?.MatchedBlockTypeId is { } blockTypeId ? retirements.RetiringOwnerOf(blockTypeId) : null;
    }
}

internal sealed class WorkflowVersionBlockWalk
{
    private const int MaxRemembered = 4096;

    internal sealed record Reach(Guid WorkflowId, string? MatchedBlockTypeId);

    private sealed record VersionFacts(Guid WorkflowId, IReadOnlySet<string> BlockTypeIds, IReadOnlyList<Guid> Callees);

    private readonly ConcurrentDictionary<Guid, VersionFacts> facts = new();

    public async Task<Reach?> FindAsync(
        WorkflowDbContext workflowDb, Guid versionId, Func<string, bool> matches, CancellationToken cancellationToken)
    {
        var root = await FactsOfAsync(workflowDb, versionId, cancellationToken).ConfigureAwait(false);
        if (root is null) return null;
        var matched = root.BlockTypeIds.FirstOrDefault(matches)
            ?? await CalleeMatchAsync(workflowDb, root, matches, cancellationToken).ConfigureAwait(false);
        return new Reach(root.WorkflowId, matched);
    }

    public async Task<IReadOnlySet<string>> CollectAsync(WorkflowDbContext workflowDb, Guid versionId, CancellationToken cancellationToken)
    {
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = await FactsOfAsync(workflowDb, versionId, cancellationToken).ConfigureAwait(false);
        if (root is null) return collected;
        collected.UnionWith(root.BlockTypeIds);
        await foreach (var callee in CalleesOfAsync(workflowDb, root, cancellationToken).ConfigureAwait(false))
            collected.UnionWith(callee.BlockTypeIds);
        return collected;
    }

    private async Task<VersionFacts?> FactsOfAsync(WorkflowDbContext workflowDb, Guid versionId, CancellationToken cancellationToken)
    {
        if (facts.TryGetValue(versionId, out var known)) return known;
        var row = await workflowDb.WorkflowVersions.AsNoTracking()
            .Where(version => version.Id == versionId)
            .Select(version => new { version.WorkflowId, version.DefinitionJson })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null) return null;
        var computed = new VersionFacts(
            row.WorkflowId,
            WorkflowDefinitionBlockTypes.Collect(row.DefinitionJson).ToHashSet(StringComparer.OrdinalIgnoreCase),
            SubWorkflowReferences.Read(row.DefinitionJson).ToList());
        if (facts.Count >= MaxRemembered) facts.Clear();
        facts[versionId] = computed;
        return computed;
    }

    private async Task<string?> CalleeMatchAsync(
        WorkflowDbContext workflowDb, VersionFacts root, Func<string, bool> matches, CancellationToken cancellationToken)
    {
        await foreach (var callee in CalleesOfAsync(workflowDb, root, cancellationToken).ConfigureAwait(false))
        {
            if (callee.BlockTypeIds.FirstOrDefault(matches) is { } matched) return matched;
        }

        return null;
    }

    private async IAsyncEnumerable<VersionFacts> CalleesOfAsync(
        WorkflowDbContext workflowDb, VersionFacts root, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = new HashSet<Guid> { root.WorkflowId };
        var pending = new Queue<Guid>(root.Callees);
        while (pending.TryDequeue(out var callee))
        {
            if (!seen.Add(callee)) continue;
            var currentVersionId = await workflowDb.Workflows.AsNoTracking()
                .Where(workflow => workflow.Id == callee)
                .Select(workflow => workflow.CurrentVersionId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (currentVersionId is not { } versionId) continue;
            var calleeFacts = await FactsOfAsync(workflowDb, versionId, cancellationToken).ConfigureAwait(false);
            if (calleeFacts is null) continue;
            yield return calleeFacts;
            foreach (var next in calleeFacts.Callees) pending.Enqueue(next);
        }
    }
}

internal enum ScriptBlockStart
{
    Runs,
    SwitchedOff,
    PluginMissing,
}

internal interface IWorkflowScriptingStartGate
{
    Task<ScriptBlockStart> JudgeAsync(Guid versionId, CancellationToken cancellationToken);
}

internal sealed class WorkflowScriptingStartGate(
    IServiceScopeFactory scopes,
    IDeploymentCapabilities capabilities,
    WorkflowBlockRegistry blocks,
    ISystemClock clock,
    ILogger<WorkflowScriptingStartGate> logger) : IWorkflowScriptingStartGate
{
    private const int MaxRemembered = 4096;

    private readonly WorkflowVersionBlockWalk walk = new();

    private readonly ConcurrentDictionary<Guid, bool> announced = new();

    public async Task<ScriptBlockStart> JudgeAsync(Guid versionId, CancellationToken cancellationToken)
    {
        var switchedOff = !capabilities.IsOn(CapabilitySwitches.CSharpScripting);
        if (!switchedOff && blocks.Find(WorkflowScriptingSwitch.ScriptBlockTypeId) is not null) return ScriptBlockStart.Runs;
        await using var scope = scopes.CreateAsyncScope();
        var workflowDb = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var reach = await walk.FindAsync(workflowDb, versionId, WorkflowScriptingSwitch.IsScriptBlockId, cancellationToken).ConfigureAwait(false);
        if (reach?.MatchedBlockTypeId is null) return ScriptBlockStart.Runs;
        if (!switchedOff) return ScriptBlockStart.PluginMissing;
        if (announced.TryAdd(versionId, true))
        {
            if (announced.Count >= MaxRemembered) announced.Clear();
            await RaiseAsync(scope.ServiceProvider, workflowDb, versionId, reach.WorkflowId, cancellationToken).ConfigureAwait(false);
        }

        return ScriptBlockStart.SwitchedOff;
    }

    private async Task RaiseAsync(IServiceProvider services, WorkflowDbContext workflowDb, Guid versionId, Guid workflowId, CancellationToken cancellationToken)
    {
        try
        {
            var kind = AlertKindCatalog.All[AlertKind];
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["workflowId"] = workflowId.ToString("D") });
            var name = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflow.Id == workflowId).Select(workflow => workflow.Name)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? workflowId.ToString("D");
            var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
            {
                ["setting"] = CapabilitySwitches.CSharpScripting.Setting,
                ["name"] = name,
            });
            var alerts = services.GetRequiredService<IAlertRegistry>();
            await alerts.RaiseAsync(
                new AlertRaiseRequest(fingerprint, kind.Severity!.Value, new AlertPayload(message, null, null, kind.DocumentationPath, null), clock.UtcNow),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await alerts.ClearAsync(fingerprint.Hash, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            announced.TryRemove(versionId, out _);
            throw;
        }
        catch (Exception exception)
        {
            announced.TryRemove(versionId, out _);
            logger.LogWarning(exception, "The scripting-switched-off alert for workflow {WorkflowId} was not recorded.", workflowId);
        }
    }

    internal const string AlertKind = "workflow.scripting_switched_off";
}

internal sealed class WorkflowEnabledGate(IServiceScopeFactory scopes, ILogger<WorkflowEnabledGate> logger) : IWorkflowEnabledGate
{
    public async Task<bool> IsEnabledAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var stored = await scope.ServiceProvider.GetRequiredService<IWorkflowEnabledStates>()
                .FindAsync(workflowId, cancellationToken).ConfigureAwait(false);
            return WorkflowEnabledPolicy.Resolve(stored);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Whether workflow {WorkflowId} is enabled could not be read; the start goes ahead.", workflowId);
            return WorkflowEnabledPolicy.WhenUnreadable;
        }
    }
}
