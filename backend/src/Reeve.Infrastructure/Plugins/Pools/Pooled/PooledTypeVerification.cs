using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Grains;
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
    Task EnsureAsync(string poolId, PooledTypeSource source, CancellationToken cancellationToken);

    void Forget(string pluginTypeId);

    bool IsVerifying(PoolReplicaId replicaId, string pluginTypeId) => false;

    event Action<PooledTypeRefusal>? Refused;
}

internal interface IPooledTypeJudge
{
    PooledTypeRefusal? Judge(string poolId, PooledTypeSource source, PluginTypeDescriptor described);

    PooledTypeRefusal Refuse(string poolId, PooledTypeSource source, DescribeRefusal refused);

    bool IsBetweenBuilds(string poolId);
}

internal sealed class PooledTypeVerification(
    TimeProvider timeProvider,
    PoolFailures failures,
    IPluginFileLists lists,
    Func<PluginRuntimeRecords> records,
    IServiceScopeFactory scopeFactory,
    Func<GrainPoolCallers> callers,
    Func<IPoolObserverRegistrations> registrations,
    string backendReplicaId,
    ILogger<PooledTypeVerification> logger) : IPooledTypeVerification, IPooledTypeJudge
{
    public static readonly TimeSpan DescribeBudget = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan RegistrationWait = TimeSpan.FromSeconds(10);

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
    [SingleNodeState("The verification verdicts this process holds for the types of the pools it verified against, keyed by pool and declaration. A peer replica verifies for itself, and a restarted process starts with none and verifies each type again when it next uses it.")]
    private readonly Dictionary<string, Dictionary<string, Task>> verdicts = [];
    [SingleNodeState("The refusals this process raised for the declarations it verified, keyed by type, pool, file and declaration. A refusal is kept on this replica only: a peer replica refuses from its own verification, and the refusal ends when the type is registered again, released, a later verification of the same file and declaration passes in the same pool, or the process restarts.")]
    private readonly Dictionary<string, PooledTypeRefusal> refusals = new(StringComparer.Ordinal);
    [SingleNodeState("The describe calls this process has open to the pools, so that a pool may read the files of the type it is verifying from this replica before the type is assigned to it. A peer replica serves its own describes, and a restarted process has none open.")]
    private readonly Dictionary<(PoolReplicaId Replica, string TypeKey), int> describing = [];
    private readonly ConditionalWeakTable<PluginDeclaration, string> canonicalForms = new();

    public event Action<PooledTypeRefusal>? Refused;

    public Task EnsureAsync(string poolId, PooledTypeSource source, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(poolId);
        ArgumentNullException.ThrowIfNull(source);
        Task shared;
        TaskCompletionSource? mine = null;
        var key = KeyOf(source, poolId);
        lock (sync)
        {
            if (refusals.TryGetValue(key, out var kept))
            {
                return Task.FromException(Failure(kept, kept: true));
            }

            var ofReplica = VerdictsOf(poolId);
            if (!ofReplica.TryGetValue(key, out shared!))
            {
                mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ofReplica[key] = shared = mine.Task;
            }
        }

        if (mine is not null)
        {
            _ = VerifyAsync(poolId, source, key, mine);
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

    public bool IsBetweenBuilds(string poolId) => callers().For(poolId).Builds is not PoolBuildSpread.Uniform;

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

            foreach (var ofPool in verdicts.Values)
            {
                foreach (var key in ofPool.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    ofPool.Remove(key);
                }
            }
        }
    }

    private async Task VerifyAsync(string poolId, PooledTypeSource source, string key, TaskCompletionSource verdict)
    {
        PooledTypeRefusal? refusal = null;
        Exception? transient = null;
        try
        {
            var answer = await DescribeAsync(poolId, source).ConfigureAwait(false);
            if (PluginDeclarations.FirstDifference(source.Declared, PluginDeclarations.Of(answer)) is { } difference)
            {
                if (IsBetweenBuilds(poolId))
                {
                    throw failures.DescribeBetweenBuilds(
                        source.PluginTypeId, poolId, PluginCallCodes.DeclarationMismatch,
                        $"its declaration differs at {difference}.");
                }

                refusal = new PooledTypeRefusal(
                    poolId,
                    source.PluginTypeId,
                    source.Version,
                    source.AssemblyPath,
                    PluginCallCodes.DeclarationMismatch,
                    PooledCallFailures.RefusedInPool(
                        NativePluginRefusals.DeclarationMismatchProblem(source.PluginTypeId, source.Version, difference), poolId));
            }
        }
        catch (PooledPluginCallException exception) when (JudgingCodes.Contains(exception.Code) && !IsBetweenBuilds(poolId))
        {
            refusal = new PooledTypeRefusal(
                poolId, source.PluginTypeId, source.Version, source.AssemblyPath, exception.Code,
                PooledCallFailures.RefusedInPool(PoolCallLimits.CutMessage(exception.Message), poolId));
        }
        catch (PooledPluginCallException exception) when (JudgingCodes.Contains(exception.Code))
        {
            transient = failures.DescribeBetweenBuilds(source.PluginTypeId, poolId, exception.Code, exception.Message);
        }
        catch (Exception exception)
        {
            transient = exception;
        }

        if (transient is not null)
        {
            lock (sync)
            {
                _ = Drop(poolId, key, verdict.Task);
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

        var outcome = Refuse(poolId, key, verdict.Task, refusal);
        if (outcome == RefusalOutcome.Raised)
        {
            Report(refusal);
        }

        verdict.SetException(Failure(refusal, outcome != RefusalOutcome.NotKept));
    }

    private async Task<PluginTypeDescriptor> DescribeAsync(string poolId, PooledTypeSource source)
    {
        var open = (PoolHostObservers.IdOf(backendReplicaId, poolId), source.PluginTypeId.ToLowerInvariant());
        lock (sync)
        {
            describing[open] = describing.GetValueOrDefault(open) + 1;
        }

        try
        {
            return await DescribeOpenAsync(poolId, source).ConfigureAwait(false);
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

    private async Task<PluginTypeDescriptor> DescribeOpenAsync(string poolId, PooledTypeSource source)
    {
        var caller = callers().For(poolId);
        if (!caller.IsConnected)
        {
            throw failures.PoolNotRunningForVerification(source.PluginTypeId, poolId, "its client is not connected");
        }

        using var budget = new CancellationTokenSource(DescribeBudget, timeProvider);
        try
        {
            await AwaitRegistrationAsync(poolId, source.PluginTypeId, budget.Token).ConfigureAwait(false);
            var list = await lists.OfAsync(source.AssemblyPath, budget.Token).ConfigureAwait(false);
            return await caller.DescribeAsync(
                new TypeDescribe(source.PluginTypeId, list.EntryPath, list.Digest, backendReplicaId), DescribeBudget, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw failures.DescribeOverran(source.PluginTypeId, poolId, DescribeBudget);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
            throw failures.PoolEndedDuringVerification(source.PluginTypeId, poolId);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
            throw failures.DescribeOverran(source.PluginTypeId, poolId, DescribeBudget);
        }
        catch (PoolCallException exception)
        {
            throw failures.Map(exception, poolId);
        }
    }

    private async Task AwaitRegistrationAsync(string poolId, string pluginTypeId, CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(RegistrationWait, timeProvider);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            await registrations().WhenRegisteredAsync(poolId, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw failures.PoolNotRegisteredForVerification(pluginTypeId, poolId);
        }
    }

    private RefusalOutcome Refuse(string poolId, string key, Task verdict, PooledTypeRefusal refusal)
    {
        lock (sync)
        {
            if (!Drop(poolId, key, verdict))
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

    private Dictionary<string, Task> VerdictsOf(string poolId)
    {
        if (!verdicts.TryGetValue(poolId, out var existing))
        {
            verdicts[poolId] = existing = new Dictionary<string, Task>(StringComparer.Ordinal);
        }

        return existing;
    }

    private bool Drop(string poolId, string key, Task verdict)
    {
        if (verdicts.TryGetValue(poolId, out var ofPool)
            && ofPool.TryGetValue(key, out var current)
            && ReferenceEquals(current, verdict))
        {
            return ofPool.Remove(key);
        }

        return false;
    }

    private PooledPluginCallException Failure(PooledTypeRefusal refusal, bool kept) =>
        PooledCallFailures.Verification(refusal.Code, kept ? $"{refusal.Problem} {KeptUntil}" : refusal.Problem);

    private static string KeyPrefix(string pluginTypeId) => pluginTypeId.ToLowerInvariant() + "\n";

    private string KeyOf(PooledTypeSource source, string poolId) =>
        KeyPrefix(source.PluginTypeId) + poolId + "\n" + source.AssemblySha256.ToLowerInvariant() + "\n" + canonicalForms.GetValue(source.Declared, PluginDeclarations.Canonical);
}
