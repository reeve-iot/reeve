using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal interface IObservationViewStore
{
    Task<ObservationCursorBatch> ReadCursorsAsync(IReadOnlyList<Guid> instanceIds, CancellationToken ct = default);

    Task<bool> RequestCheckpointAsync(Guid instanceId, TimeSpan minInterval, CancellationToken ct = default);
}

internal sealed record ObservationReaderView(ObservationReaderStatus Status, Guid CurrentSession, long LastQ,
    ObservationPosition LiveApplied);

internal interface IObservationReaderViews
{
    ObservationReaderView? Find(Guid instanceId);

    Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct);
}

internal interface IWorkloadObservationViews
{
    IWorkloadObservationView For(Guid pluginInstanceId);
}

internal sealed record ObservationViewServices(
    IObservationReplicationMode ReplicationMode,
    IWorkloadSessionRegistry Sessions,
    Func<IObservationReaderViews> Readers,
    IObservationViewStore Store,
    ObservationLocalSessions LocalSessions,
    TimeProvider Time,
    ILogger Logger,
    Func<Guid, bool> SingleCopy);

internal sealed class WorkloadObservationViews : IWorkloadObservationViews
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ObservationViewServices _services;

    public WorkloadObservationViews(
        IServiceScopeFactory scopeFactory,
        IObservationReplicationMode replicationMode,
        IWorkloadSessionRegistry sessions,
        Func<IObservationReaderViews> readers,
        IObservationViewStore store,
        ObservationLocalSessions localSessions,
        TimeProvider time,
        ILogger<WorkloadObservationViews> logger,
        Func<Guid, bool> singleCopy)
    {
        ArgumentNullException.ThrowIfNull(readers);
        ArgumentNullException.ThrowIfNull(singleCopy);
        _scopeFactory = scopeFactory;
        var resolved = new Lazy<IObservationReaderViews>(readers, LazyThreadSafetyMode.PublicationOnly);
        _services = new ObservationViewServices(replicationMode, sessions, () => resolved.Value, store, localSessions, time, logger, singleCopy);
    }

    internal IObservationReplicationMode ReplicationMode => _services.ReplicationMode;

    internal Func<Guid, bool> SingleCopy => _services.SingleCopy;

    public IWorkloadObservationView For(Guid pluginInstanceId) =>
        new WorkloadObservationView(pluginInstanceId, new ScopeResolvingWorkloadInstanceRepository(_scopeFactory), _services);
}

internal sealed class NoWorkloadObservationViews : IWorkloadObservationViews
{
    public static readonly NoWorkloadObservationViews Instance = new();

    private NoWorkloadObservationViews()
    {
    }

    public IWorkloadObservationView For(Guid pluginInstanceId) => NoWorkloadObservationView.Instance;
}

internal sealed class NoWorkloadObservationView : IWorkloadObservationView
{
    public static readonly NoWorkloadObservationView Instance = new();

    private NoWorkloadObservationView()
    {
    }

    public ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default) =>
        new(WorkloadObservationView.Nothing);

    public ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default) =>
        new(WorkloadObservationView.Nothing);

    public ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default) => ValueTask.CompletedTask;
}

internal sealed partial class WorkloadObservationView(
    Guid pluginInstanceId,
    IWorkloadInstanceRepository instanceRepository,
    ObservationViewServices services) : IWorkloadObservationView
{
    internal static readonly TimeSpan CatchUpNudge = TimeSpan.FromMilliseconds(20);

    internal static readonly TimeSpan OwnedFor = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MaxWait = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    internal static readonly ObservationFreshness Nothing = new(ObservationAvailability.Unavailable, false, null, false);

    private readonly Lock _ownedLock = new();
    private Task<HashSet<Guid>>? _owned;
    private long _ownedAt;

    public async ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default)
    {
        try
        {
            if (!await OwnsAsync(instanceId, ct).ConfigureAwait(false)) return Nothing;
            return await SnapshotAsync(instanceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Degraded(ex, instanceId, "freshness");
            return Nothing;
        }
    }

    public async ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout,
        CancellationToken ct = default)
    {
        var freshness = Nothing;
        try
        {
            if (!await OwnsAsync(instanceId, ct).ConfigureAwait(false)) return Nothing;
            freshness = await SnapshotAsync(instanceId, ct).ConfigureAwait(false);
            if (freshness.Availability != ObservationAvailability.Replicated) return freshness;
            if (services.Readers().Find(instanceId) is null) return NotReached(freshness);

            var batch = await services.Store.ReadCursorsAsync([instanceId], ct).ConfigureAwait(false);
            if (batch.Cursors.GetValueOrDefault(instanceId) is not { } cursor) return NotReached(freshness);
            var behind = Behind(batch.RedisTime, cursor.HighWaterAt);
            var paused = IsPaused(cursor);
            freshness = freshness with { BehindOwner = behind, OwnerPaused = paused };
            if (paused) return freshness;

            await WaitAsync(instanceId, cursor, timeout, ct).ConfigureAwait(false);
            var (caught, reader) = await ObserveAsync(instanceId, ct).ConfigureAwait(false);
            return caught.Availability == ObservationAvailability.Replicated
                ? caught with
                {
                    Complete = caught.Complete && reader is not null && Reached(reader.Status.Applied, cursor),
                    BehindOwner = behind,
                    OwnerPaused = paused,
                }
                : caught;
        }
        catch (Exception ex)
        {
            Degraded(ex, instanceId, "catch-up");
            return NotReached(freshness);
        }
    }

    public async ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default)
    {
        try
        {
            if (!services.ReplicationMode.Enabled) return;
            if (!await OwnsAsync(instanceId, ct).ConfigureAwait(false)) return;
            await services.Store.RequestCheckpointAsync(instanceId, ObservationCheckpointer.HintInterval, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Degraded(ex, instanceId, "checkpoint hint");
        }
    }

    private async ValueTask<ObservationFreshness> SnapshotAsync(Guid instanceId, CancellationToken ct) =>
        (await ObserveAsync(instanceId, ct).ConfigureAwait(false)).Freshness;

    private async ValueTask<(ObservationFreshness Freshness, ObservationReaderView? Reader)> ObserveAsync(Guid instanceId,
        CancellationToken ct)
    {
        var locality = await services.Sessions.GetLocalityAsync(instanceId, ct).ConfigureAwait(false);
        var local = locality == WorkloadSessionLocality.Local
            || (locality == WorkloadSessionLocality.Remote && services.SingleCopy(pluginInstanceId));
        if (!services.ReplicationMode.Enabled)
            return (local ? new ObservationFreshness(ObservationAvailability.Local, LocalComplete(instanceId), null, false) : Nothing,
                null);

        var reader = services.Readers().Find(instanceId);
        var status = reader?.Status;
        if (local)
            return (new ObservationFreshness(ObservationAvailability.Local, LocalComplete(instanceId), null,
                IsPaused(status?.Cursor)), reader);
        if (status is { Availability: ObservationAvailability.Replicated })
            return (new ObservationFreshness(ObservationAvailability.Replicated, status.Complete,
                Behind(status.RedisTime, status.Cursor?.HighWaterAt) + Age(status.PolledAt), IsPaused(status.Cursor)), reader);
        return (Nothing with { OwnerPaused = IsPaused(status?.Cursor) }, reader);
    }

    private static ObservationFreshness NotReached(ObservationFreshness freshness) =>
        freshness.Availability == ObservationAvailability.Replicated ? freshness with { Complete = false } : freshness;

    private async Task WaitAsync(Guid instanceId, ObservationCursor cursor, TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero) return;
        var readers = services.Readers();
        using var limit = new CancellationTokenSource(timeout > MaxWait ? Timeout.InfiniteTimeSpan : timeout, services.Time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            while (true)
            {
                if (Published(readers.Find(instanceId), cursor)) return;
                if (PollWorthMaking(readers.Find(instanceId), cursor))
                {
                    if (!await readers.PollNowAsync(instanceId, bound.Token).ConfigureAwait(false)) return;
                    if (Published(readers.Find(instanceId), cursor)) return;
                }

                await Task.Delay(CatchUpNudge, services.Time, bound.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool Published(ObservationReaderView? reader, ObservationCursor cursor) =>
        reader is null || Reached(reader.Status.Applied, cursor);

    private static bool PollWorthMaking(ObservationReaderView? reader, ObservationCursor cursor) =>
        reader is not null && (!Read(reader, cursor) || Reached(reader.LiveApplied, cursor));

    private static bool Read(ObservationReaderView reader, ObservationCursor cursor) =>
        reader.CurrentSession == cursor.SessionId && reader.LastQ >= cursor.HighWaterQ;

    private static bool Reached(ObservationPosition applied, ObservationCursor cursor) =>
        applied.Session == cursor.SessionId && applied.Q >= cursor.HighWaterQ;

    private async ValueTask<bool> OwnsAsync(Guid instanceId, CancellationToken ct)
    {
        Task<HashSet<Guid>> owned;
        lock (_ownedLock)
        {
            var expired = services.Time.GetElapsedTime(Interlocked.Read(ref _ownedAt)) >= OwnedFor;
            var stale = _owned is null || _owned.IsFaulted || _owned.IsCanceled || (_owned.IsCompletedSuccessfully && expired);
            if (stale) _owned = ReadOwnedAsync();
            owned = _owned!;
        }

        return (await owned.WaitAsync(ct).ConfigureAwait(false)).Contains(instanceId);
    }

    private async Task<HashSet<Guid>> ReadOwnedAsync()
    {
        var rows = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, CancellationToken.None)
            .ConfigureAwait(false);
        Interlocked.Exchange(ref _ownedAt, services.Time.GetTimestamp());
        return rows.Select(row => row.Id).ToHashSet();
    }

    private bool LocalComplete(Guid instanceId) => services.LocalSessions.OwnerComplete(instanceId) ?? true;

    private static bool IsPaused(ObservationCursor? cursor) => !string.IsNullOrEmpty(cursor?.Paused);

    private static TimeSpan? Behind(DateTimeOffset redisTime, DateTimeOffset? highWaterAt)
    {
        if (highWaterAt is not { } at || redisTime == default || at == default) return null;
        var behind = redisTime - at;
        return behind > TimeSpan.Zero ? behind : TimeSpan.Zero;
    }

    private TimeSpan Age(long? polledAt) => polledAt is { } at ? services.Time.GetElapsedTime(at) : TimeSpan.Zero;

    private void Degraded(Exception ex, Guid instanceId, string what) =>
        LogObservationAnswerDegraded(services.Logger, ex, what, instanceId, pluginInstanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The observation {What} of workload instance {InstanceId} could not be answered for plugin instance {PluginInstanceId}; it reports what it has")]
    private static partial void LogObservationAnswerDegraded(ILogger logger, Exception exception, string what, Guid instanceId, Guid pluginInstanceId);
}
