using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Plugins.Runtime;

public sealed record TypeRuntimeState(
    string PluginTypeId,
    ReplicaTypeState State,
    string? Version,
    SafeModeCause SafeMode,
    IReadOnlyList<FaultOccurrences> Occurrences)
{
    public BlockSwapOutcome? Blocks { get; init; }

    public AlertSubscriberSwapOutcome? AlertSubscribers { get; init; }

    public BlockRetirementOutcome? Retirement { get; init; }
}

public sealed class PluginRuntimeRecords
{
    private readonly ConcurrentDictionary<Guid, InstanceRecord> _instances = new();
    private readonly ConcurrentDictionary<string, BlockSwapOutcome> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AlertSubscriberSwapOutcome> _alertSubscribers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BlockRetirementOutcome> _retirements = new(StringComparer.OrdinalIgnoreCase);
    private readonly PluginRegistry _registry;
    private readonly NativeBootLedger _ledger;
    private readonly SafeModeCause _safeMode;
    private readonly TaskCompletionSource _bootFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile HashSet<string> _targetable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private volatile bool _targetableKnown;
    private volatile bool _stopping;
    private int _bootWaiters;
    private readonly HashSet<string> _bootKindChangesRecorded = new(StringComparer.OrdinalIgnoreCase);

    public PluginRuntimeRecords(
        PluginRegistry registry,
        NativeBootLedger ledger,
        ISafeModeState safeMode,
        IReplicaIdentity replicaIdentity,
        ReplicaProcessIdentity process,
        ISystemClock clock,
        IHostApplicationLifetime lifetime)
    {
        _registry = registry;
        _ledger = ledger;
        _safeMode = !safeMode.IsActive
            ? SafeModeCause.Off
            : safeMode.IsAutoEngaged ? SafeModeCause.AutoAfterBootFailures : SafeModeCause.Manual;
        Occurrences = new OccurrenceLog(replicaIdentity.ReplicaId, process.Local.ProcessId, clock);
        foreach (var fault in ledger.Occurrences)
        {
            Occurrences.Record(fault.PluginTypeId, new FaultSubject.Registration(fault.PluginTypeId), fault.Version, fault.Reason);
        }

        _registry.Changed += RaiseChanged;
        lifetime.ApplicationStopping.Register(Stop);
    }

    public event Action<string>? Changed;

    public event Action<InstanceRecord>? InstanceStatusChanged;

    public event Action<Guid>? InstanceStopCompleted;

    public event Action? TargetableMayHaveChanged;

    public void NoteTargetableMayHaveChanged() => TargetableMayHaveChanged?.Invoke();

    public OccurrenceLog Occurrences { get; }

    public bool IsStopping => _stopping;

    public bool IsBootFinished => _bootFinished.Task.IsCompleted;

    public Task BootFinished => _bootFinished.Task;

    public SafeModeCause SafeMode => _safeMode;

    public IReadOnlySet<string> Targetable => _targetable;

    public bool IsTargetable(string pluginTypeId) => _targetable.Contains(pluginTypeId);

    public bool IsTargetableKnown => _targetableKnown;

    public InstanceRecord? Get(Guid instanceId) => _instances.TryGetValue(instanceId, out var record) ? record : null;

    public IReadOnlyList<InstanceRecord> ForType(string pluginTypeId) =>
        _instances.Values
            .Where(r => string.Equals(r.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public void SetStarting(Guid instanceId, string pluginTypeId) =>
        Write(new InstanceRecord(instanceId, pluginTypeId, null, InstanceStatus.Starting));

    public void SetStartingVersion(Guid instanceId, string pluginTypeId, string? version) =>
        Write(new InstanceRecord(instanceId, pluginTypeId, version, InstanceStatus.Starting));

    public void SetFinal(Guid instanceId, string pluginTypeId, string? version, InstanceStatus status) =>
        Write(new InstanceRecord(instanceId, pluginTypeId, version, status));

    public void NoteStopCompleted(Guid instanceId)
    {
        if (!_stopping)
            InstanceStopCompleted?.Invoke(instanceId);
    }

    public void Remove(Guid instanceId)
    {
        if (_stopping || !_instances.TryRemove(instanceId, out var removed))
        {
            return;
        }

        RaiseChanged(removed.PluginTypeId);
    }

    public FaultOccurrences? RecordOccurrence(string pluginTypeId, FaultSubject subject, string? version, string reason) =>
        RaiseWhenRecorded(pluginTypeId, Occurrences.Record(pluginTypeId, subject, version, reason));

    public FaultOccurrences? RecordOccurrenceUnlessRepeated(string pluginTypeId, FaultSubject subject, string? version, string reason) =>
        RaiseWhenRecorded(pluginTypeId, Occurrences.RecordUnlessRepeated(pluginTypeId, subject, version, reason));

    private FaultOccurrences? RaiseWhenRecorded(string pluginTypeId, FaultOccurrences? occurrence)
    {
        if (occurrence is not null)
        {
            RaiseChanged(pluginTypeId);
        }

        return occurrence;
    }

    public void MarkBootFinished() => _bootFinished.TrySetResult();

    public async Task<bool> WaitForBootAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _bootWaiters);
        try
        {
            await Task.WhenAny(_bootFinished.Task, _stopped.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
            return _bootFinished.Task.IsCompleted;
        }
        finally
        {
            Interlocked.Decrement(ref _bootWaiters);
        }
    }

    internal int BootWaiters => Volatile.Read(ref _bootWaiters);

    public void ReplaceTargetable(IEnumerable<string> pluginTypeIds)
    {
        _targetable = new HashSet<string>(pluginTypeIds, StringComparer.OrdinalIgnoreCase);
        _targetableKnown = true;
        foreach (var (pluginTypeId, version) in _ledger.TypesWithoutFactory)
        {
            if (!_targetable.Contains(pluginTypeId) || _registry.Find(pluginTypeId) is not null)
            {
                continue;
            }

            lock (_bootKindChangesRecorded)
            {
                if (!_bootKindChangesRecorded.Add(pluginTypeId))
                {
                    continue;
                }
            }

            RecordOccurrence(pluginTypeId, new FaultSubject.Registration(pluginTypeId), version, "kind changed");
        }
    }

    public void RecordBlocks(string pluginTypeId, BlockSwapOutcome outcome)
    {
        _blocks[pluginTypeId] = outcome;
        RaiseChanged(pluginTypeId);
    }

    public void RecordAlertSubscribers(string pluginTypeId, AlertSubscriberSwapOutcome outcome)
    {
        _alertSubscribers[pluginTypeId] = outcome;
        RaiseChanged(pluginTypeId);
    }

    public void ForgetPartSwaps(string pluginTypeId)
    {
        var forgotBlocks = _blocks.TryRemove(pluginTypeId, out _);
        if (_alertSubscribers.TryRemove(pluginTypeId, out _) || forgotBlocks)
            RaiseChanged(pluginTypeId);
    }

    public void RecordRetirement(string pluginTypeId, BlockRetirementOutcome outcome)
    {
        _retirements[pluginTypeId] = outcome;
        RaiseChanged(pluginTypeId);
    }

    public void ForgetRetirement(string pluginTypeId)
    {
        if (_retirements.TryRemove(pluginTypeId, out _))
            RaiseChanged(pluginTypeId);
    }

    public bool HasBlockOutcome(string pluginTypeId) => _blocks.ContainsKey(pluginTypeId) || _retirements.ContainsKey(pluginTypeId);

    public IReadOnlyCollection<string> WithBlockOutcomes => [.. _blocks.Keys.Union(_retirements.Keys, StringComparer.OrdinalIgnoreCase)];

    public TypeRuntimeState Read(string pluginTypeId)
    {
        var registered = _registry.FindRegistered(pluginTypeId);
        var state = ReplicaTypeStateFunction.Compute(new TypeStateInput(
            IsBootFinished,
            registered is not null,
            registered?.Version,
            ForType(pluginTypeId),
            _ledger.RegisteredPartsOf(pluginTypeId)));
        return new TypeRuntimeState(pluginTypeId, state.State, state.Version, _safeMode, Occurrences.ForType(pluginTypeId))
        {
            Blocks = _blocks.GetValueOrDefault(pluginTypeId),
            AlertSubscribers = _alertSubscribers.GetValueOrDefault(pluginTypeId),
            Retirement = _retirements.GetValueOrDefault(pluginTypeId),
        };
    }

    public IReadOnlyList<TypeRuntimeState> ReadAll() =>
        _targetable.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).Select(Read).ToList();

    private void Write(InstanceRecord record)
    {
        if (_stopping)
        {
            return;
        }

        _instances.TryGetValue(record.InstanceId, out var previous);
        _instances[record.InstanceId] = record;
        if (record.Status == InstanceStatus.Running)
        {
            Occurrences.EndStretch(new FaultSubject.Instance(record.InstanceId));
        }

        RaiseChanged(record.PluginTypeId);
        if (previous?.Status != record.Status)
            InstanceStatusChanged?.Invoke(record);
    }

    private void Stop()
    {
        _stopping = true;
        Occurrences.Freeze();
        _stopped.TrySetResult();
    }

    private void RaiseChanged(string pluginTypeId) => Changed?.Invoke(pluginTypeId);
}
