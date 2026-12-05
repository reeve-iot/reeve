using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledTypeSource(
    string PluginTypeId, string? Version, string AssemblyPath, string AssemblySha256, PluginDeclaration Declared);

internal sealed record PooledTypeRefusal(string PluginTypeId, string? Version, string AssemblyPath, string Code, string Problem);

internal interface IPooledTypeVerification
{
    Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken);

    PooledTypeRefusal? RefusalOf(string pluginTypeId);

    void Forget(string pluginTypeId);

    event Action<PooledTypeRefusal>? Refused;
}

internal sealed class PooledTypeVerification(
    TimeProvider timeProvider,
    Func<PluginRuntimeRecords> records,
    IServiceScopeFactory scopeFactory,
    ILogger<PooledTypeVerification> logger) : IPooledTypeVerification
{
    public static readonly TimeSpan DescribeBudget = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> JudgingCodes =
    [
        PluginCallCodes.AssemblyNotLoadable,
        PluginCallCodes.TypeNotFound,
        PluginCallCodes.FactoryFailed,
        PluginCallCodes.HostTypeMissing,
        PluginCallCodes.PluginFailed,
        PoolCallCodes.ResponseTooLarge,
        PoolCallCodes.MalformedResponse,
    ];

    private readonly Lock sync = new();
    [SingleNodeState("The verification verdicts this process holds for the types of its own pool replicas, keyed by replica and declaration. A peer replica verifies against its own pools, and a restarted process starts with none and verifies each type again when it next uses it.")]
    private readonly Dictionary<PoolReplicaId, Dictionary<string, Task>> verdicts = [];
    [SingleNodeState("The refusals this process raised for the declarations it verified. A refusal is kept on this replica only: a peer replica refuses from its own verification, and the refusal ends when the type is registered again, released or matched by the same key later, or when the process restarts.")]
    private readonly Dictionary<string, PooledTypeRefusal> refusals = new(StringComparer.Ordinal);
    [SingleNodeState("The last refusal this process kept for each type, shown while the type is refused. It is kept on this replica only, until the type is registered again, released or matched by the same key later, or the process restarts, and a peer replica shows its own.")]
    private readonly Dictionary<string, KeptRefusal> lastRefusals = new(StringComparer.OrdinalIgnoreCase);

    public event Action<PooledTypeRefusal>? Refused;

    public Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(replica);
        ArgumentNullException.ThrowIfNull(source);
        Task shared;
        TaskCompletionSource? mine = null;
        var key = KeyOf(source);
        lock (sync)
        {
            if (refusals.TryGetValue(key, out var kept))
            {
                return Task.FromException(Failure(kept));
            }

            var ofReplica = VerdictsOf(replica);
            if (!ofReplica.TryGetValue(key, out shared!))
            {
                mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ofReplica[key] = shared = mine.Task;
            }
        }

        if (mine is not null)
        {
            _ = VerifyAsync(replica, source, key, mine);
        }

        return shared.WaitAsync(cancellationToken);
    }

    public PooledTypeRefusal? RefusalOf(string pluginTypeId)
    {
        lock (sync)
        {
            return lastRefusals.GetValueOrDefault(pluginTypeId)?.Refusal;
        }
    }

    public void Forget(string pluginTypeId)
    {
        var prefix = KeyPrefix(pluginTypeId);
        lock (sync)
        {
            lastRefusals.Remove(pluginTypeId);
            foreach (var key in refusals.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                refusals.Remove(key);
            }

            foreach (var ofReplica in verdicts.Values)
            {
                foreach (var key in ofReplica.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    ofReplica.Remove(key);
                }
            }
        }
    }

    private async Task VerifyAsync(PoolReplica replica, PooledTypeSource source, string key, TaskCompletionSource verdict)
    {
        PooledTypeRefusal? refusal = null;
        Exception? transient = null;
        try
        {
            var answer = await DescribeAsync(replica, source).ConfigureAwait(false);
            if (PluginDeclarations.FirstDifference(source.Declared, PluginDeclarations.Of(answer)) is { } difference)
            {
                refusal = new PooledTypeRefusal(
                    source.PluginTypeId,
                    source.Version,
                    source.AssemblyPath,
                    PluginCallCodes.DeclarationMismatch,
                    NativePluginRefusals.DeclarationMismatchProblem(source.PluginTypeId, source.Version, difference));
            }
        }
        catch (PooledPluginCallException exception) when (JudgingCodes.Contains(exception.Code))
        {
            refusal = new PooledTypeRefusal(
                source.PluginTypeId, source.Version, source.AssemblyPath, exception.Code, PoolCallLimits.CutMessage(exception.Message)!);
        }
        catch (Exception exception)
        {
            transient = exception;
        }

        if (transient is not null)
        {
            lock (sync)
            {
                _ = Drop(replica, key, verdict.Task);
            }

            verdict.SetException(transient);
            return;
        }

        if (refusal is null)
        {
            ClearRefusal(key, source.PluginTypeId);
            verdict.SetResult();
            return;
        }

        if (Refuse(replica, source, key, verdict.Task, refusal))
        {
            Report(refusal);
        }

        verdict.SetException(Failure(refusal));
    }

    private async Task<PluginTypeDescriptor> DescribeAsync(PoolReplica replica, PooledTypeSource source)
    {
        using var budget = new CancellationTokenSource(DescribeBudget, timeProvider);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, replica.Lost);
        try
        {
            return await replica.Caller.CallAsync(
                LifecycleTargets.Describe,
                new DescribeTypeRequest(source.AssemblyPath, source.PluginTypeId),
                PoolPluginJson.Default.DescribeTypeRequest,
                PoolPluginJson.Default.PluginTypeDescriptor,
                new PoolCallOptions(DescribeBudget, Class: PoolCallClass.Urgent),
                bound.Token).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
            throw PooledCallFailures.PoolNotRunningForVerification(source.PluginTypeId, "the pool process ended");
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
            throw PooledCallFailures.PoolNotRunningForVerification(
                source.PluginTypeId, $"the pool did not describe the type within {DescribeBudget.TotalSeconds:0} s");
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested || replica.Lost.IsCancellationRequested)
        {
            throw PooledCallFailures.PoolNotRunningForVerification(
                source.PluginTypeId, replica.Lost.IsCancellationRequested ? "the pool process ended" : $"the pool did not describe the type within {DescribeBudget.TotalSeconds:0} s");
        }
        catch (PoolCallException exception)
        {
            throw PooledCallFailures.Map(exception);
        }
    }

    private bool Refuse(PoolReplica replica, PooledTypeSource source, string key, Task verdict, PooledTypeRefusal refusal)
    {
        lock (sync)
        {
            if (!Drop(replica, key, verdict))
            {
                return false;
            }

            if (!refusals.TryAdd(key, refusal))
            {
                return false;
            }

            lastRefusals[source.PluginTypeId] = new KeptRefusal(key, refusal);
            return true;
        }
    }

    private void ClearRefusal(string key, string pluginTypeId)
    {
        lock (sync)
        {
            refusals.Remove(key);
            if (lastRefusals.TryGetValue(pluginTypeId, out var last) && last.Key == key)
            {
                lastRefusals.Remove(pluginTypeId);
            }
        }
    }

    private void Report(PooledTypeRefusal refusal)
    {
        logger.LogError(
            "The plugin type '{PluginTypeId}' is refused in the pool ({Code}): {Problem}",
            refusal.PluginTypeId, refusal.Code, refusal.Problem);
        try
        {
            records().RecordOccurrence(
                refusal.PluginTypeId, new FaultSubject.Registration(refusal.PluginTypeId), refusal.Version, NativePluginRefusals.Occurrence(refusal.Code, refusal.Problem));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The refusal of the plugin type '{PluginTypeId}' could not be recorded.", refusal.PluginTypeId);
        }

        _ = AuditAsync(refusal);
        try
        {
            Refused?.Invoke(refusal);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "A subscriber of the refusal of the plugin type '{PluginTypeId}' failed.", refusal.PluginTypeId);
        }
    }

    private async Task AuditAsync(PooledTypeRefusal refusal)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await writer.WriteAsync(new AuditEntry(
                null, "plugin.load.rejected", "PluginType", null,
                new { pluginTypeId = refusal.PluginTypeId, reason = refusal.Code })).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The plugin.load.rejected audit entry of the plugin type '{PluginTypeId}' could not be written.", refusal.PluginTypeId);
        }
    }

    private Dictionary<string, Task> VerdictsOf(PoolReplica replica)
    {
        if (verdicts.TryGetValue(replica.ReplicaId, out var existing))
        {
            return existing;
        }

        var created = new Dictionary<string, Task>(StringComparer.Ordinal);
        verdicts[replica.ReplicaId] = created;
        var replicaId = replica.ReplicaId;
        _ = replica.Lost.Register(() =>
        {
            lock (sync)
            {
                verdicts.Remove(replicaId);
            }
        });
        return created;
    }

    private bool Drop(PoolReplica replica, string key, Task verdict)
    {
        if (verdicts.TryGetValue(replica.ReplicaId, out var ofReplica)
            && ofReplica.TryGetValue(key, out var current)
            && ReferenceEquals(current, verdict))
        {
            return ofReplica.Remove(key);
        }

        return false;
    }

    private static PooledPluginCallException Failure(PooledTypeRefusal refusal) =>
        PooledCallFailures.Verification(refusal.Code, refusal.Problem);

    private static string KeyPrefix(string pluginTypeId) => pluginTypeId.ToLowerInvariant() + "\n";

    private static string KeyOf(PooledTypeSource source) =>
        KeyPrefix(source.PluginTypeId) + source.AssemblySha256.ToLowerInvariant() + "\n" + PluginDeclarations.Canonical(source.Declared);

    private sealed record KeptRefusal(string Key, PooledTypeRefusal Refusal);
}
