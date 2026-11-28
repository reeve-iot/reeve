using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows;

public sealed class LiveRunsUsingBlocks(IServiceScopeFactory scopes) : ILiveRunsUsingBlocks
{
    private static readonly string[] TerminalStatuses =
    [
        nameof(WorkflowExecutionStateStatus.Completed),
        nameof(WorkflowExecutionStateStatus.Failed),
        nameof(WorkflowExecutionStateStatus.Cancelled),
    ];

    public async Task<IReadOnlyList<LiveBlockRun>> ListAsync(
        IReadOnlyCollection<string> blockTypeIds, CancellationToken cancellationToken)
    {
        if (blockTypeIds.Count == 0)
            return [];

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var live = await db.WorkflowExecutionStates.AsNoTracking()
            .Where(state => !TerminalStatuses.Contains(state.Status))
            .Select(state => new LiveState(state.ExecutionId, state.WorkflowId, state.WorkflowVersion, state.Status, state.PinnedVersionsJson))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (live.Count == 0)
            return [];

        var workflowIds = live.Select(state => state.WorkflowId).Distinct().ToList();
        var numbered = await db.WorkflowVersions.AsNoTracking()
            .Where(version => workflowIds.Contains(version.WorkflowId))
            .Select(version => new { version.Id, version.WorkflowId, version.VersionNumber })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var versionIdOf = numbered.ToDictionary(version => (version.WorkflowId, version.VersionNumber), version => version.Id);

        var namedByRun = live.ToDictionary(state => state.ExecutionId, state => VersionsNamedBy(state, versionIdOf));
        var named = namedByRun.Values.SelectMany(ids => ids ?? []).Distinct().ToList();
        var definitions = await db.WorkflowVersions.AsNoTracking()
            .Where(version => named.Contains(version.Id))
            .Select(version => new { version.Id, version.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var wanted = new HashSet<string>(blockTypeIds, StringComparer.OrdinalIgnoreCase);
        var holding = definitions
            .Where(version => WorkflowDefinitionBlockTypes.Collect(version.DefinitionJson).Any(wanted.Contains))
            .Select(version => version.Id)
            .ToHashSet();

        var usingRuns = live.Where(state => namedByRun[state.ExecutionId] is not { } ids || ids.Any(holding.Contains)).ToList();
        if (usingRuns.Count == 0)
            return [];

        var usedWorkflowIds = usingRuns.Select(state => state.WorkflowId).Distinct().ToList();
        var names = await db.Workflows.AsNoTracking()
            .Where(workflow => usedWorkflowIds.Contains(workflow.Id))
            .Select(workflow => new { workflow.Id, workflow.Name })
            .ToDictionaryAsync(workflow => workflow.Id, workflow => workflow.Name, cancellationToken).ConfigureAwait(false);

        return usingRuns
            .Select(state => new LiveBlockRun(
                state.ExecutionId,
                state.WorkflowId,
                names.GetValueOrDefault(state.WorkflowId),
                Enum.TryParse<WorkflowExecutionStateStatus>(state.Status, out var status) ? status : WorkflowExecutionStateStatus.Running))
            .OrderBy(run => run.WorkflowName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(run => run.ExecutionId)
            .ToList();
    }

    private sealed record LiveState(Guid ExecutionId, Guid WorkflowId, int WorkflowVersion, string Status, string? PinnedVersionsJson);

    private static HashSet<Guid>? VersionsNamedBy(LiveState state, IReadOnlyDictionary<(Guid, int), Guid> versionIdOf)
    {
        var named = new HashSet<Guid>();
        if (versionIdOf.TryGetValue((state.WorkflowId, state.WorkflowVersion), out var own))
            named.Add(own);
        if (string.IsNullOrWhiteSpace(state.PinnedVersionsJson))
            return named;
        try
        {
            var manifest = JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(state.PinnedVersionsJson, WorkflowGraphHelpers.JsonOptions);
            if (manifest is not null)
                named.UnionWith(manifest.Values);
        }
        catch (JsonException)
        {
            return null;
        }

        return named;
    }
}
