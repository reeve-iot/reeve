using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.Feeds;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Feeds;
using Reeve.PluginAbstractions;
using static Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemoteRoster;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds;

internal sealed class PublisherRig : IAsyncDisposable
{
    public static readonly Guid Device = Guid.Parse("5b1c2d3e-4f50-4a61-8b72-93a4b5c6d7e8");

    public static readonly DateTimeOffset Captured = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    private readonly IReplicaRosterReader roster = Substitute.For<IReplicaRosterReader>();
    private readonly List<IRemoteRefreshObserver> observers = [];
    private readonly Guid hostProcess = Guid.NewGuid();
    private int sentinels;

    public PublisherRig()
    {
        State = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        Typed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(true);
        Remote = new RemotePoolInstances(
            roster, Options.Create(new ClusterOptions { StatusReportInterval = TimeSpan.FromSeconds(5) }), coordination, Time, () => observers,
            NullLogger<RemotePoolInstances>.Instance);
        Publisher = new PooledFeedStatePublisher(State, Typed, Bus, Remote, Time, Logs);
        observers.Add(Publisher);
    }

    public FakeTimeProvider Time { get; } = new(Now);

    public InfrastructureDeviceStateFeed State { get; }

    public InfrastructureTypedDeviceStateFeed Typed { get; }

    public PublishingBus Bus { get; } = new();

    public RecordingLogger<PooledFeedStatePublisher> Logs { get; } = new();

    public RemotePoolInstances Remote { get; }

    public PooledFeedStatePublisher Publisher { get; }

    public static async Task<PublisherRig> StartAsync()
    {
        var rig = new PublisherRig();
        await rig.Publisher.StartAsync(CancellationToken.None);
        return rig;
    }

    public async Task SubscriberReportsAsync(bool subscribed)
    {
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(Of(
            Report("reeve-1", hostProcess, Pool("garage", null, null, Instance()) with { FeedSubscribed = subscribed }))));
        await Remote.RefreshAsync(CancellationToken.None);
    }

    public void RosterFails() =>
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ReplicaRoster>(new InvalidOperationException("database down")));

    public Task PublishStateAsync(string sourceId, string? stateJson = "{}", Guid? device = null) =>
        State.PublishAsync(new DeviceStateSnapshot(device ?? Device, sourceId, stateJson, Captured, null), CancellationToken.None);

    public Task PublishTypedAsync(string sourceId, Guid stampSource, long version, Guid? device = null)
    {
        var snapshot = new TypedDeviceSnapshot(
            device ?? Device, sourceId, "Light", true, new Dictionary<string, JsonElement> { ["on"] = JsonSerializer.SerializeToElement(true) }, Captured);
        return Typed.PublishAsync(
            snapshot,
            new Dictionary<string, Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue?>(),
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(stampSource, version),
            CancellationToken.None);
    }

    public async Task SettledAsync()
    {
        var sentinel = $"sentinel-{Interlocked.Increment(ref sentinels)}";
        await PublishStateAsync(sentinel);
        await Bus.WaitForSourceAsync(sentinel);
    }

    public async ValueTask DisposeAsync() => await Publisher.DisposeAsync();

    internal sealed class PublishingBus : IClusterBus
    {
        private readonly object gate = new();
        private readonly List<PooledFeedStateMessage> published = [];
        private readonly List<(string Source, TaskCompletionSource Signal)> waiters = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> countWaiters = [];
        private readonly List<string> channels = [];
        private TaskCompletionSource? hold;
        private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<PooledFeedStateMessage> Published
        {
            get
            {
                lock (gate)
                {
                    return [.. published];
                }
            }
        }

        public IReadOnlyList<PooledFeedStateMessage> Real => [.. Published.Where(message => !message.SourceId.StartsWith("sentinel-", StringComparison.Ordinal))];

        public IReadOnlyList<string> Channels
        {
            get
            {
                lock (gate)
                {
                    return [.. channels];
                }
            }
        }

        public Task EnteredAsync()
        {
            lock (gate)
            {
                return entered.Task.WaitAsync(FeedEndpointRig.Guard);
            }
        }

        public Action Hold()
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                hold = release;
                entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return () => release.TrySetResult();
        }

        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            PublishCountedAsync(channel, payload, cancellationToken);

        public async Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
        {
            Task? held;
            lock (gate)
            {
                held = hold?.Task;
                entered.TrySetResult();
            }

            if (held is not null)
            {
                await held.WaitAsync(FeedEndpointRig.Guard, cancellationToken);
            }

            lock (gate)
            {
                channels.Add(channel);
                published.Add((PooledFeedStateMessage)(object)payload!);
                foreach (var waiter in waiters.Where(waiter => published[^1].SourceId == waiter.Source).ToList())
                {
                    waiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }

                foreach (var waiter in countWaiters.Where(waiter => published.Count >= waiter.Count).ToList())
                {
                    countWaiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }

            return 1;
        }

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null) =>
            throw new NotSupportedException();

        public Task WaitForSourceAsync(string sourceId)
        {
            TaskCompletionSource signal;
            lock (gate)
            {
                if (published.Any(message => message.SourceId == sourceId))
                {
                    return Task.CompletedTask;
                }

                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((sourceId, signal));
            }

            return signal.Task.WaitAsync(FeedEndpointRig.Guard);
        }

        public Task WaitForCountAsync(int count)
        {
            TaskCompletionSource signal;
            lock (gate)
            {
                if (published.Count >= count)
                {
                    return Task.CompletedTask;
                }

                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                countWaiters.Add((count, signal));
            }

            return signal.Task.WaitAsync(FeedEndpointRig.Guard);
        }
    }

    internal sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly RecordingLogger inner = new();

        public IReadOnlyList<RecordingLogger.LoggedEntry> Warnings => [.. inner.Entries.Where(entry => entry.Level == LogLevel.Warning)];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
