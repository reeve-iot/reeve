using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledTypeSource(
    string PluginTypeId, string? Version, string AssemblyPath, string AssemblySha256, PluginDeclaration Declared);

internal sealed record PooledTypeRefusal(string PoolId, string PluginTypeId, string? Version, string AssemblyPath, string Code, string Problem);

internal interface IPooledTypeVerification
{
    Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken);

    void Forget(string pluginTypeId);

    bool IsVerifying(PoolReplicaId replicaId, string pluginTypeId) => false;

    event Action<PooledTypeRefusal>? Refused;
}

internal interface IPooledTypeJudge
{
    PooledTypeRefusal? Judge(string poolId, PooledTypeSource source, PluginTypeDescriptor described);

    PooledTypeRefusal Refuse(string poolId, PooledTypeSource source, DescribeRefusal refused);
}

internal sealed class PooledTypeVerification(
    TimeProvider timeProvider,
    PoolCalls calls,
    IPluginFileLists lists,
    Func<PluginRuntimeRecords> records,
    IServiceScopeFactory scopeFactory,
    ILogger<PooledTypeVerification> logger) : IPooledTypeVerification, IPooledTypeJudge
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

    internal static bool RefusesTheBuild(string code) =>
        code == PluginCallCodes.DeclarationMismatch || JudgingCodes.Contains(code);

    private const string KeptUntil =
        "This verdict is kept until the type is installed again or the backend restarts; a restart of the pool does not clear it.";

    private enum RefusalOutcome
    {
        NotKept,
        KeptBefore,
        Raised,
    }

    private readonly Lock sync = new();
    [SingleNodeState("The verification verdicts this process holds for the types of its own pool replicas, keyed by replica and declaration. A peer replica verifies against its own pools, and a restarted process starts with none and verifies each type again when it next uses it.")]
    private readonly Dictionary<PoolReplicaId, Dictionary<string, Task>> verdicts = [];
    [SingleNodeState("The refusals this process raised for the declarations it verified, keyed by type, pool, file and declaration. A refusal is kept on this replica only: a peer replica refuses from its own verification, and the refusal ends when the type is registered again, released, a later verification of the same file and declaration passes in the same pool, or the process restarts.")]
    private readonly Dictionary<string, PooledTypeRefusal> refusals = new(StringComparer.Ordinal);
    [SingleNodeState("The describe calls this process has open to its own pool replicas, so that the pool may read the files of the type it is verifying before the type is assigned to it. A peer replica serves its own pools, and a restarted process has none open.")]
    private readonly Dictionary<(PoolReplicaId Replica, string TypeKey), int> describing = [];
    private readonly ConditionalWeakTable<PluginDeclaration, string> canonicalForms = new();

    public event Action<PooledTypeRefusal>? Refused;

    public Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(replica);
        ArgumentNullException.ThrowIfNull(source);
        Task shared;
        TaskCompletionSource? mine = null;
        var key = KeyOf(source, replica);
        lock (sync)
        {
            if (refusals.TryGetValue(key, out var kept))
            {
                return Task.FromException(Failure(kept, kept: true));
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

    public PooledTypeRefusal? Judge(string poolId, PooledTypeSource source, PluginTypeDescriptor described)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(described);
        var key = KeyOf(source, poolId);
        if (PluginDeclarations.FirstDifference(source.Declared, PluginDeclarations.Of(described)) is not { } difference)
        {
            ClearRefusal(key);
            return null;
        }

        var refusal = new PooledTypeRefusal(
            poolId,
            source.PluginTypeId,
            source.Version,
            source.AssemblyPath,
            PluginCallCodes.DeclarationMismatch,
            PooledCallFailures.RefusedInPool(
                NativePluginRefusals.DeclarationMismatchProblem(source.PluginTypeId, source.Version, difference), poolId));
        bool raised;
        lock (sync)
        {
            raised = refusals.TryAdd(key, refusal);
        }

        if (raised)
        {
            Report(refusal);
        }

        return refusal;
    }

    public PooledTypeRefusal Refuse(string poolId, PooledTypeSource source, DescribeRefusal refused)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(refused);
        var refusal = new PooledTypeRefusal(
            poolId, source.PluginTypeId, source.Version, source.AssemblyPath, refused.Code,
            PooledCallFailures.RefusedInPool(PoolCallLimits.CutMessage(refused.Message), poolId));
        bool raised;
        lock (sync)
        {
            raised = refusals.TryAdd(KeyOf(source, poolId), refusal);
        }

        if (raised)
        {
            Report(refusal);
        }

        return refusal;
    }

    public bool IsVerifying(PoolReplicaId replicaId, string pluginTypeId)
    {
        lock (sync)
        {
            return describing.ContainsKey((replicaId, pluginTypeId.ToLowerInvariant()));
        }
    }

    public void Forget(string pluginTypeId)
    {
        var prefix = KeyPrefix(pluginTypeId);
        lock (sync)
        {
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
                    replica.PoolId,
                    source.PluginTypeId,
                    source.Version,
                    source.AssemblyPath,
                    PluginCallCodes.DeclarationMismatch,
                    PooledCallFailures.RefusedInPool(
                        NativePluginRefusals.DeclarationMismatchProblem(source.PluginTypeId, source.Version, difference), replica.PoolId));
            }
        }
        catch (PooledPluginCallException exception) when (JudgingCodes.Contains(exception.Code))
        {
            refusal = new PooledTypeRefusal(
                replica.PoolId, source.PluginTypeId, source.Version, source.AssemblyPath, exception.Code,
                PooledCallFailures.RefusedInPool(PoolCallLimits.CutMessage(exception.Message), replica.PoolId));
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
            ClearRefusal(key);
            verdict.SetResult();
            return;
        }

        var outcome = Refuse(replica, key, verdict.Task, refusal);
        if (outcome == RefusalOutcome.Raised)
        {
            Report(refusal);
        }

        verdict.SetException(Failure(refusal, outcome != RefusalOutcome.NotKept));
    }

    private async Task<PluginTypeDescriptor> DescribeAsync(PoolReplica replica, PooledTypeSource source)
    {
        var open = (replica.ReplicaId, source.PluginTypeId.ToLowerInvariant());
        lock (sync)
        {
            describing[open] = describing.GetValueOrDefault(open) + 1;
        }

        try
        {
            return await DescribeOpenAsync(replica, source).ConfigureAwait(false);
        }
        finally
        {
            lock (sync)
            {
                if (describing[open] == 1)
                {
                    describing.Remove(open);
                }
                else
                {
                    describing[open]--;
                }
            }
        }
    }

    private async Task<PluginTypeDescriptor> DescribeOpenAsync(PoolReplica replica, PooledTypeSource source)
    {
        if (replica.Lost.IsCancellationRequested)
        {
            throw calls.Failures.PoolNotRunningForVerification(source.PluginTypeId, replica.PoolId, calls.Failures.PoolEndedReason(replica.PoolId));
        }

        PluginFileList list;
        try
        {
            list = await lists.OfAsync(source.AssemblyPath, replica.Lost).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (replica.Lost.IsCancellationRequested)
        {
            throw calls.Failures.PoolEndedDuringVerification(source.PluginTypeId, replica.PoolId);
        }

        using var budget = new CancellationTokenSource(DescribeBudget, timeProvider);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, replica.Lost);
        try
        {
            return await calls.CallAsync(
                replica.ReplicaId,
                LifecycleTargets.Describe,
                new DescribeTypeRequest(list.EntryPath, source.PluginTypeId, list.Digest),
                PoolPluginJson.Default.DescribeTypeRequest,
                PoolPluginJson.Default.PluginTypeDescriptor,
                new PoolCallOptions(DescribeBudget, Class: PoolCallClass.Urgent),
                bound.Token).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
            throw calls.Failures.PoolEndedDuringVerification(source.PluginTypeId, replica.PoolId);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
            throw calls.Failures.DescribeOverran(source.PluginTypeId, replica.PoolId, DescribeBudget);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested || replica.Lost.IsCancellationRequested)
        {
            throw replica.Lost.IsCancellationRequested
                ? calls.Failures.PoolEndedDuringVerification(source.PluginTypeId, replica.PoolId)
                : calls.Failures.DescribeOverran(source.PluginTypeId, replica.PoolId, DescribeBudget);
        }
        catch (PoolCallException exception)
        {
            throw calls.Failures.Map(exception, replica.PoolId);
        }
    }

    private RefusalOutcome Refuse(PoolReplica replica, string key, Task verdict, PooledTypeRefusal refusal)
    {
        lock (sync)
        {
            if (!Drop(replica, key, verdict))
            {
                return RefusalOutcome.NotKept;
            }

            return refusals.TryAdd(key, refusal) ? RefusalOutcome.Raised : RefusalOutcome.KeptBefore;
        }
    }

    private void ClearRefusal(string key)
    {
        lock (sync)
        {
            refusals.Remove(key);
        }
    }

    private void Report(PooledTypeRefusal refusal)
    {
        logger.LogError(
            "The plugin type '{PluginTypeId}' is refused ({Code}): {Problem}",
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
                new { pluginTypeId = refusal.PluginTypeId, poolId = refusal.PoolId, reason = refusal.Code })).ConfigureAwait(false);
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

    private PooledPluginCallException Failure(PooledTypeRefusal refusal, bool kept) =>
        PooledCallFailures.Verification(refusal.Code, kept ? $"{refusal.Problem} {KeptUntil}" : refusal.Problem);

    private static string KeyPrefix(string pluginTypeId) => pluginTypeId.ToLowerInvariant() + "\n";

    private string KeyOf(PooledTypeSource source, PoolReplica replica) => KeyOf(source, replica.PoolId);

    private string KeyOf(PooledTypeSource source, string poolId) =>
        KeyPrefix(source.PluginTypeId) + poolId + "\n" + source.AssemblySha256.ToLowerInvariant() + "\n" + canonicalForms.GetValue(source.Declared, PluginDeclarations.Canonical);
}
