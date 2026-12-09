using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.ModuleSwap;

public sealed partial class ModuleSwapReporter : IModuleSwapReporter, IPluginRuntimeState, IDisposable
{
    private readonly IClusterBus _bus;
    private readonly IReplicaIdentity _replicaIdentity;
    private readonly ReplicaProcessIdentity _process;
    private readonly IWorkloadClock _clock;
    private readonly PluginRuntimeRecords _records;
    private readonly ITargetableTypes _targetable;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly TimeProvider _time;
    private readonly TimeSpan _window;
    private readonly ILogger<ModuleSwapReporter> _logger;

    private readonly object _gate = new();
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private bool _refreshPending;
    private ITimer? _timer;
    private ITimer? _retryTimer;
    private bool _disposed;
    private int _failedReads;
    private long _sequence;
    private readonly object _sequenceGate = new();
    private readonly HashSet<string> _publishedOutcomeOnly = new(StringComparer.OrdinalIgnoreCase);
    private Func<ModuleSwapAck, CancellationToken, Task>? _fold;
    private IDisposable? _subscription;

    public ModuleSwapReporter(
        IClusterBus bus,
        IReplicaIdentity replicaIdentity,
        ReplicaProcessIdentity process,
        IWorkloadClock clock,
        PluginRuntimeRecords records,
        ITargetableTypes targetable,
        TimeProvider time,
        IOptions<PluginsOptions> options,
        ILogger<ModuleSwapReporter> logger)
    {
        _bus = bus;
        _replicaIdentity = replicaIdentity;
        _process = process;
        _clock = clock;
        _records = records;
        _targetable = targetable;
        _time = time;
        _window = options.Value.RuntimePublishWindow;
        _logger = logger;

        _records.Changed += OnChanged;
        _records.TargetableMayHaveChanged += OnTargetableMayHaveChanged;

        _subscription = _bus.Subscribe<ModuleSwapAck>(
            ClusterChannels.ModuleSwapAck,
            (msg, ct) => OnBusMessageAsync(msg, ct),
            onReconcile: ct => ReconnectAsync(ct));
    }

    public TypeRuntimeState Read(string pluginTypeId) => _records.Read(pluginTypeId);

    public IReadOnlyList<TypeRuntimeState> ReadAll() => _records.ReadAll();

    public Task PublishNowAsync(string pluginTypeId, CancellationToken cancellationToken = default) =>
        PublishAsync([pluginTypeId], cancellationToken);

    public void FoldPublishesInto(Func<ModuleSwapAck, CancellationToken, Task> fold) => _fold = fold;

    public async Task AnnounceAllLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (!_records.IsBootFinished)
        {
            return;
        }

        await RefreshTargetableAsync(cancellationToken).ConfigureAwait(false);
        await PublishAsync(_records.Targetable.Concat(_records.WithBlockOutcomes), cancellationToken).ConfigureAwait(false);
    }

    internal Task OnBusMessageAsync(ModuleSwapAck message, CancellationToken cancellationToken) =>
        message.IsAnnounceNudge ? AnnounceAllLoadedAsync(cancellationToken) : Task.CompletedTask;

    internal async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        if (await _records.WaitForBootAsync(cancellationToken).ConfigureAwait(false))
        {
            await AnnounceAllLoadedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static string? VersionOf(TypeRuntimeState state) => state.State switch
    {
        ReplicaTypeState.LoadedAt or ReplicaTypeState.LoadedAtNeedsRestart or ReplicaTypeState.RegisteredAtNothingRunning
            => state.Version,
        _ => null,
    };

    private void OnChanged(string pluginTypeId)
    {
        lock (_gate)
        {
            _pending.Add(pluginTypeId);
            Arm();
        }
    }

    private void OnTargetableMayHaveChanged()
    {
        lock (_gate)
        {
            _refreshPending = true;
            Arm();
        }
    }

    private void Arm()
    {
        if (_timer is null && !_disposed && _records.IsBootFinished && !_records.IsStopping)
        {
            _timer = _time.CreateTimer(state => _ = FlushAsync(), null, _window, Timeout.InfiniteTimeSpan);
        }
    }

    private void RetryRead(int failures)
    {
        lock (_gate)
        {
            if (_disposed || _records.IsStopping)
            {
                return;
            }

            _retryTimer?.Dispose();
            _retryTimer = _time.CreateTimer(state =>
            {
                lock (_gate)
                {
                    _refreshPending = true;
                }

                _ = FlushAsync();
            }, null, _window * Math.Pow(2, Math.Min(failures - 1, 6)), Timeout.InfiniteTimeSpan);
        }
    }

    private async Task FlushAsync()
    {
        List<string> changed;
        bool refresh;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            changed = _pending.ToList();
            _pending.Clear();
            refresh = _refreshPending;
            _refreshPending = false;
            _timer?.Dispose();
            _timer = null;
        }

        try
        {
            var before = _records.Targetable;
            if (refresh)
            {
                await RefreshTargetableAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await PublishAsync(changed.Concat(_records.Targetable.Except(before, StringComparer.OrdinalIgnoreCase)), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Module-swap reporter: a coalesced publish failed; the next change or nudge publishes again.");
        }
    }

    private async Task RefreshTargetableAsync(CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _records.ReplaceTargetable(await _targetable.ReadAsync(cancellationToken).ConfigureAwait(false));
            _failedReads = 0;
            lock (_gate)
            {
                _retryTimer?.Dispose();
                _retryTimer = null;
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            var failures = ++_failedReads;
            LogTargetableTypesReadFailed(_logger, failures == 1 ? LogLevel.Warning : LogLevel.Debug, ex, failures);
            if (!_records.IsTargetableKnown)
            {
                RetryRead(failures);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task PublishAsync(IEnumerable<string> pluginTypeIds, CancellationToken cancellationToken)
    {
        foreach (var pluginTypeId in pluginTypeIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (_records.IsStopping || !_records.IsBootFinished)
            {
                return;
            }

            ModuleSwapAck ack;
            lock (_sequenceGate)
            {
                if (!ClaimPublish(pluginTypeId))
                {
                    continue;
                }

                ack = AckOf(_records.Read(pluginTypeId));
            }

            if (_fold is { } fold)
            {
                await fold(ack, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await _bus.PublishAsync(ClusterChannels.ModuleSwapAck, ack, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning(ex, "Module-swap reporter: failed to publish the state of '{PluginTypeId}'.", pluginTypeId);
            }
        }
    }

    private bool ClaimPublish(string pluginTypeId)
    {
        if (_records.IsTargetable(pluginTypeId))
        {
            _publishedOutcomeOnly.Remove(pluginTypeId);
            return true;
        }

        if (_records.HasBlockOutcome(pluginTypeId))
        {
            _publishedOutcomeOnly.Add(pluginTypeId);
            return true;
        }

        return _publishedOutcomeOnly.Remove(pluginTypeId);
    }

    private ModuleSwapAck AckOf(TypeRuntimeState state) =>
        new(_replicaIdentity.ReplicaId, state.PluginTypeId, VersionOf(state) ?? ModuleSwapAck.Sentinel, _clock.UtcNow)
        {
            State = WireName(state.State.ToString()),
            SafeMode = WireName(state.SafeMode.ToString()),
            Occurrences = state.Occurrences.Select(o => new ModuleSwapOccurrence(
                o.Key.Subject is FaultSubject.Instance instance ? instance.InstanceId : null,
                o.Key.Version, o.Count, o.LatestReason, o.LatestAtUtc, o.FirstSequence, o.LatestSequence)).ToList(),
            Incarnation = _process.Local.ProcessId,
            Sequence = ++_sequence,
            Blocks = state.Blocks is { } blocks ? ModuleSwapBlocks.Of(blocks) : null,
            AlertSubscribers = state.AlertSubscribers is { } alertSubscribers ? ModuleSwapAlertSubscribers.Of(alertSubscribers) : null,
            Retirement = state.Retirement is { } retirement ? ModuleSwapRetirement.Of(retirement) : null,
        };

    private static string WireName(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    public void Dispose()
    {
        _records.Changed -= OnChanged;
        _records.TargetableMayHaveChanged -= OnTargetableMayHaveChanged;
        lock (_gate)
        {
            _disposed = true;
            _retryTimer?.Dispose();
            _retryTimer = null;
            _timer?.Dispose();
            _timer = null;
        }

        _subscription?.Dispose();
        _subscription = null;
    }

    [LoggerMessage(Message = "Module-swap reporter: could not re-read the targetable types ({Failures} in a row); keeping the set it had.")]
    private static partial void LogTargetableTypesReadFailed(ILogger logger, LogLevel level, Exception exception, int failures);
}
