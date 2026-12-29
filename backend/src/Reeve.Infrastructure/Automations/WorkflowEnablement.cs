using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations;

internal static class WorkflowEnabledPolicy
{
    internal const bool WhenNoRow = true;

    internal static bool Resolve(bool? stored) => stored ?? WhenNoRow;

    internal static bool Resolve(IReadOnlyDictionary<Guid, bool> stored, Guid workflowId) =>
        Resolve(stored.TryGetValue(workflowId, out var value) ? value : null);

    internal static async Task<bool?> FindAsync(ReeveDbContext db, Guid workflowId, CancellationToken cancellationToken) =>
        await db.WorkflowEnabledStates.AsNoTracking()
            .Where(state => state.WorkflowId == workflowId)
            .Select(state => (bool?)state.IsEnabled)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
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
    public async Task<string?> RetiringPluginReachedAsync(Guid versionId, CancellationToken cancellationToken)
    {
        if (!retirements.AnyRetiring) return null;
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowStore>();
        var reach = await WorkflowVersionBlockWalk
            .FindAsync(store, versionId, id => retirements.RetiringOwnerOf(id) is not null, cancellationToken)
            .ConfigureAwait(false);
        return reach?.MatchedBlockTypeId is { } blockTypeId ? retirements.RetiringOwnerOf(blockTypeId) : null;
    }
}

internal static class WorkflowVersionBlockWalk
{
    internal sealed record Reach(Guid WorkflowId, string? MatchedBlockTypeId);

    internal static async Task<Reach?> FindAsync(
        IWorkflowStore store, Guid versionId, Func<string, bool> matches, CancellationToken cancellationToken)
    {
        if (await store.LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false) is not { } root) return null;
        var seen = new HashSet<Guid> { root.WorkflowId };
        var pending = new Queue<string>([root.DefinitionJson]);
        while (pending.TryDequeue(out var definition))
        {
            if (WorkflowDefinitionBlockTypes.Collect(definition).FirstOrDefault(matches) is { } matched)
                return new Reach(root.WorkflowId, matched);
            foreach (var callee in SubWorkflowReferences.Read(definition))
            {
                if (seen.Add(callee)
                    && await store.LoadCurrentVersionOfAsync(callee, cancellationToken).ConfigureAwait(false) is { } current)
                    pending.Enqueue(current.DefinitionJson);
            }
        }

        return new Reach(root.WorkflowId, null);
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

    private readonly ConcurrentDictionary<Guid, bool> announced = new();

    public async Task<ScriptBlockStart> JudgeAsync(Guid versionId, CancellationToken cancellationToken)
    {
        var switchedOff = !capabilities.IsOn(CapabilitySwitches.CSharpScripting);
        if (!switchedOff && blocks.Find(WorkflowScriptingSwitch.ScriptBlockTypeId) is not null) return ScriptBlockStart.Runs;
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowStore>();
        var reach = await WorkflowVersionBlockWalk
            .FindAsync(store, versionId, WorkflowScriptingSwitch.IsScriptBlockId, cancellationToken).ConfigureAwait(false);
        if (reach?.MatchedBlockTypeId is null) return ScriptBlockStart.Runs;
        if (!switchedOff) return ScriptBlockStart.PluginMissing;
        if (announced.TryAdd(versionId, true))
        {
            if (announced.Count >= MaxRemembered) announced.Clear();
            await RaiseAsync(scope.ServiceProvider, store, versionId, reach.WorkflowId, cancellationToken).ConfigureAwait(false);
        }

        return ScriptBlockStart.SwitchedOff;
    }

    private async Task RaiseAsync(IServiceProvider services, IWorkflowStore store, Guid versionId, Guid workflowId, CancellationToken cancellationToken)
    {
        try
        {
            var kind = AlertKindCatalog.All[AlertKind];
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["workflowId"] = workflowId.ToString("D") });
            var name = (await store.LoadAsync(workflowId, cancellationToken).ConfigureAwait(false))?.Name ?? workflowId.ToString("D");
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

internal sealed class WorkflowEnabledGate(IConfigView<WorkflowDefinitionState> workflows) : IWorkflowEnabledGate
{
    public Task<bool> IsEnabledAsync(Guid workflowId, CancellationToken cancellationToken) =>
        Task.FromResult(workflows.Current.IsEnabled(workflowId));
}
