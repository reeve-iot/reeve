using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Secrets;

public sealed partial class SecretReferencesStep(
    ISecretReferenceReader references,
    IBackendReplicas replicas,
    IReplicaRequests requests,
    IPluginInstanceManager plugins,
    CachedSecretResolver secrets,
    SecretDiagnosticsSnapshot diagnostics,
    TimeProvider time,
    ILogger<SecretReferencesStep> logger) : IMaintenanceStep
{
    public const string Name = "secret-references";

    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(60);

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var occurrences = await references.GetSecretReferenceOccurrencesAsync(stop).ConfigureAwait(false);
        var enabledPlugins = await references.GetEnabledPluginNamesAsync(stop).ConfigureAwait(false);
        var names = SecretReferenceReader.CollectRefreshReferences(occurrences);

        var answers = await AskEveryReplicaAsync(new RefreshSecretNames([.. names]), stop).ConfigureAwait(false);
        var changed = answers.Values.SelectMany(answer => answer.Changed).ToHashSet(StringComparer.Ordinal);
        var affected = occurrences
            .Where(occurrence => occurrence.OwnerType == SecretReferenceOccurrence.PluginInstance && changed.Contains(occurrence.Reference))
            .Select(occurrence => Guid.Parse(occurrence.Owner))
            .Distinct()
            .Where(enabledPlugins.ContainsKey)
            .ToDictionary(id => id, id => enabledPlugins[id]);
        var restarted = await RestartAsync(affected, stop).ConfigureAwait(false);

        if (answers.TryGetValue(replicas.Self.ReplicaId, out var own))
        {
            await RecordUnresolvedAsync(occurrences, names, own.Unresolved, stop).ConfigureAwait(false);
        }

        return new StepOutcome.Done(restarted switch
        {
            0 => null,
            1 => "1 plugin restarted",
            _ => $"{restarted} plugins restarted",
        });
    }

    private async Task<Dictionary<string, RefreshedSecretNames>> AskEveryReplicaAsync(RefreshSecretNames request, CancellationToken stop)
    {
        var asked = await Task.WhenAll(replicas.Active.Select(replica => replica.ReplicaId).Distinct(StringComparer.Ordinal)
            .Select(async replicaId => (ReplicaId: replicaId, Answer: await requests
                .AskAsync<RefreshSecretNames, RefreshedSecretNames>(replicaId, request, AnswerWithin, stop).ConfigureAwait(false))))
            .ConfigureAwait(false);
        var answers = new Dictionary<string, RefreshedSecretNames>(StringComparer.Ordinal);
        foreach (var (replicaId, answer) in asked)
        {
            if (answer is ReplicaAnswer<RefreshedSecretNames>.Answered answered)
            {
                answers.Add(replicaId, answered.Value);
            }
            else
            {
                LogNoAnswer(logger, replicaId);
            }
        }

        return answers.Count > 0
            ? answers
            : throw new InvalidOperationException("No replica answered, so no secret was read again. The log of each replica names the reason.");
    }

    private async Task<int> RestartAsync(Dictionary<Guid, string> affected, CancellationToken stop)
    {
        var restarted = 0;
        var failed = new List<string>();
        foreach (var (id, name) in affected)
        {
            try
            {
                switch (await plugins.RestartInstanceWithResultAsync(id, stop).ConfigureAwait(false))
                {
                    case CallResult.Ok:
                        restarted++;
                        break;
                    case CallResult.Gone or CallResult.NotStarted:
                        break;
                    case var result:
                        LogNotRestarted(logger, name, id, result.GetType().Name);
                        failed.Add(name);
                        break;
                }
            }
            catch (Exception exception)
            {
                LogNotRestarted(logger, name, id, exception.GetType().Name);
                failed.Add(name);
            }
        }

        return failed.Count == 0
            ? restarted
            : throw new InvalidOperationException(
                $"A secret changed, but these plugins were not restarted with the new value: {string.Join(", ", failed)}. Restart them on their pages.");
    }

    private async Task RecordUnresolvedAsync(
        IReadOnlyList<SecretReferenceOccurrence> occurrences, IReadOnlySet<string> refreshed, IEnumerable<string> unresolved, CancellationToken stop)
    {
        var failed = unresolved.ToHashSet(StringComparer.Ordinal);
        foreach (var reference in occurrences.Select(occurrence => occurrence.Reference).Distinct(StringComparer.Ordinal).Where(reference => !refreshed.Contains(reference)))
        {
            try
            {
                _ = await secrets.ResolveUncachedAsync(reference, stop).ConfigureAwait(false);
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                failed.Add(reference);
            }
        }

        diagnostics.RecordScan(occurrences.Count(occurrence => failed.Contains(occurrence.Reference)), time.GetUtcNow());
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The replica {ReplicaId} did not say which secrets changed; this pass goes on without it.")]
    private static partial void LogNoAnswer(ILogger logger, string replicaId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The plugin {Plugin} ({InstanceId}) was not restarted after a secret changed ({Result}).")]
    private static partial void LogNotRestarted(ILogger logger, string plugin, Guid instanceId, string result);
}
