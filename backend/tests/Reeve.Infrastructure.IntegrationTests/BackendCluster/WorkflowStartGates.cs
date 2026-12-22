using System.Collections.Concurrent;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed class EnablementBook : IWorkflowEnabledGate
{
    private readonly ConcurrentDictionary<Guid, bool> off = new();

    public void SwitchOff(Guid workflowId) => off[workflowId] = true;

    public Task<bool> IsEnabledAsync(Guid workflowId, CancellationToken cancellationToken) =>
        Task.FromResult(!off.ContainsKey(workflowId));
}

internal sealed class NothingScripted : IWorkflowScriptingStartGate
{
    public Task<ScriptBlockStart> JudgeAsync(Guid versionId, CancellationToken cancellationToken) =>
        Task.FromResult(ScriptBlockStart.Runs);
}

internal sealed class NothingRetiring : IRetiringBlocksStartGate
{
    public Task<string?> RetiringPluginReachedAsync(Guid versionId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);
}
