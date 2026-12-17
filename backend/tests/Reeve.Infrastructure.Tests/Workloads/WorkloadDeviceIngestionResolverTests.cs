using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadDeviceIngestionResolverTests
{
    private static readonly Guid PluginInstanceA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid PluginInstanceB = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static WorkloadInstance Row(Guid workloadInstanceId, Guid pluginInstanceId, string pluginTypeId = "acme/adapter", string workloadId = "wl-1")
        => WorkloadInstance.Create(workloadInstanceId, pluginInstanceId, pluginTypeId, workloadId, DateTimeOffset.UnixEpoch);

    private static (WorkloadDeviceIngestionResolver Resolver, StubWorkloadInstanceRepository Repo) Build(params WorkloadInstance[] rows)
        => Build(NullLoggerFactory.Instance, rows);

    private static (WorkloadDeviceIngestionResolver Resolver, StubWorkloadInstanceRepository Repo) Build(
        ILoggerFactory loggerFactory, params WorkloadInstance[] rows)
    {
        var repo = new StubWorkloadInstanceRepository(rows);
        var services = new ServiceCollection();
        var clock = new TestClock();
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(IngestViewCaching.Standalone(clock));
        services.AddScoped<IWorkloadInstanceRepository>(_ => repo);
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var resolver = new WorkloadDeviceIngestionResolver(
            scopeFactory,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            clock,
            loggerFactory,
            new NoOpOwnershipIndex());

        return (resolver, repo);
    }

    [Fact]
    public async Task ResolveAsync_maps_the_workload_instance_id_to_its_rows_plugin_instance_and_builds_a_sink()
    {
        var workloadInstanceId = Guid.NewGuid();
        var (resolver, repo) = Build(Row(workloadInstanceId, PluginInstanceA));
        await using var _ = resolver;

        var sink = await resolver.ResolveAsync(workloadInstanceId);

        sink.Should().NotBeNull();
        sink.Should().BeAssignableTo<IDeviceEventSink>();
        repo.LookedUp.Should().ContainSingle().Which.Should().Be(workloadInstanceId);
    }

    [Fact]
    public async Task ResolveAsync_caches_ONE_sink_per_plugin_instance_across_different_workload_instances()
    {
        var workload1 = Guid.NewGuid();
        var workload2 = Guid.NewGuid();
        var (resolver, _) = Build(
            Row(workload1, PluginInstanceA),
            Row(workload2, PluginInstanceA));
        await using var _ = resolver;

        var sink1 = await resolver.ResolveAsync(workload1);
        var sink2 = await resolver.ResolveAsync(workload2);

        sink1.Should().NotBeNull();
        sink2.Should().BeSameAs(sink1);
    }

    [Fact]
    public async Task ResolveAsync_builds_DISTINCT_sinks_for_DIFFERENT_plugin_instances()
    {
        var workloadA = Guid.NewGuid();
        var workloadB = Guid.NewGuid();
        var (resolver, _) = Build(
            Row(workloadA, PluginInstanceA),
            Row(workloadB, PluginInstanceB));
        await using var _ = resolver;

        var sinkA = await resolver.ResolveAsync(workloadA);
        var sinkB = await resolver.ResolveAsync(workloadB);

        sinkA.Should().NotBeNull();
        sinkB.Should().NotBeNull();
        sinkB.Should().NotBeSameAs(sinkA);
    }

    [Fact]
    public async Task ResolveAsync_returns_null_for_a_missing_workload_row_without_throwing()
    {
        var (resolver, _) = Build();
        await using var _ = resolver;

        var act = async () => await resolver.ResolveAsync(Guid.NewGuid());

        await act.Should().NotThrowAsync();
        (await resolver.ResolveAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task ResolveAsync_reads_the_repository_ONCE_per_session_then_serves_the_owner_from_cache()
    {
        var workload1 = Guid.NewGuid();
        var (resolver, repo) = Build(Row(workload1, PluginInstanceA));
        await using var _ = resolver;

        var sink1 = await resolver.ResolveAsync(workload1);
        var sink2 = await resolver.ResolveAsync(workload1);

        repo.LookedUp.Count(id => id == workload1).Should().Be(1);
        sink2.Should().BeSameAs(sink1);
    }

    [Fact]
    public async Task Activating_an_unrelated_plugin_does_not_drop_a_resolution_in_flight()
    {
        var workload = Guid.NewGuid();
        var repo = new StubWorkloadInstanceRepository([Row(workload, PluginInstanceA)]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.BeforeRead = async id =>
        {
            if (id == workload) { entered.SetResult(); await release.Task; }
        };
        var clock = new TestClock();
        var services = new ServiceCollection();
        services.AddSingleton(IngestViewCaching.Standalone(clock));
        services.AddScoped<IWorkloadInstanceRepository>(_ => repo);
        var provider = services.BuildServiceProvider();
        var resolver = new WorkloadDeviceIngestionResolver(provider.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance), clock,
            NullLoggerFactory.Instance, new NoOpOwnershipIndex());
        await using var _ = resolver;

        var pending = resolver.ResolveTargetAsync(workload).AsTask();
        await entered.Task;
        await resolver.ActivatePluginInstanceAsync(PluginInstanceB);
        release.SetResult();

        var target = await pending;
        target.Should().NotBeNull();
        target!.Value.ModuleInstanceId.Should().Be(PluginInstanceA);
    }

    [Fact]
    public async Task ResolveAsync_does_not_cache_a_missing_row_so_a_later_appearing_row_still_resolves()
    {
        var workload = Guid.NewGuid();
        var repo = new StubWorkloadInstanceRepository(Array.Empty<WorkloadInstance>());
        var services = new ServiceCollection();
        var clock = new TestClock();
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(IngestViewCaching.Standalone(clock));
        services.AddScoped<IWorkloadInstanceRepository>(_ => repo);
        var provider = services.BuildServiceProvider();
        var resolver = new WorkloadDeviceIngestionResolver(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            clock,
            NullLoggerFactory.Instance,
            new NoOpOwnershipIndex());
        await using var _ = resolver;

        (await resolver.ResolveAsync(workload)).Should().BeNull();
        repo.Add(Row(workload, PluginInstanceA));
        (await resolver.ResolveAsync(workload)).Should().NotBeNull();
        repo.LookedUp.Count(id => id == workload).Should().Be(2);
    }

    [Fact]
    public async Task Activating_an_instance_that_is_not_blocked_neither_reports_a_lift_nor_disposes_its_sink()
    {
        var workload = Guid.NewGuid();
        var (resolver, _) = Build(Row(workload, PluginInstanceA));
        await using var _ = resolver;
        var first = await resolver.ResolveAsync(workload);
        var generation = resolver.LifecycleGenerationOf(PluginInstanceA);

        var lifted = await resolver.TryActivatePluginInstanceAsync(PluginInstanceA);

        lifted.Should().BeFalse();
        resolver.LifecycleGenerationOf(PluginInstanceA).Should().Be(generation);
        (await resolver.ResolveAsync(workload)).Should().BeSameAs(first);
    }

    [Fact]
    public async Task Activating_a_blocked_instance_lifts_the_block_once_and_resolves_again()
    {
        var workload = Guid.NewGuid();
        var (resolver, _) = Build(Row(workload, PluginInstanceA));
        await using var _ = resolver;
        await resolver.ResolveAsync(workload);
        await resolver.RetirePluginInstanceAsync(PluginInstanceA);
        var generation = resolver.LifecycleGenerationOf(PluginInstanceA);

        var first = await resolver.TryActivatePluginInstanceAsync(PluginInstanceA);
        var second = await resolver.TryActivatePluginInstanceAsync(PluginInstanceA);

        first.Should().BeTrue();
        second.Should().BeFalse();
        resolver.LifecycleGenerationOf(PluginInstanceA).Should().Be(generation + 1);
        (await resolver.ResolveAsync(workload)).Should().NotBeNull();
    }

    [Fact]
    public async Task RetirePluginInstance_disposes_and_evicts_sink_and_owner_mapping()
    {
        var workload = Guid.NewGuid();
        var (resolver, repo) = Build(Row(workload, PluginInstanceA));
        await using var _ = resolver;
        var first = await resolver.ResolveAsync(workload);

        await resolver.RetirePluginInstanceAsync(PluginInstanceA);
        (await resolver.ResolveAsync(workload)).Should().BeNull();
        await resolver.ActivatePluginInstanceAsync(PluginInstanceA);
        var restarted = await resolver.ResolveAsync(workload);

        restarted.Should().NotBeNull().And.NotBeSameAs(first);
        repo.LookedUp.Count(id => id == workload).Should().Be(3);
    }

    [Fact]
    public async Task ForgetPluginInstance_after_row_removal_clears_the_retired_owner_mapping()
    {
        var workload = Guid.NewGuid();
        var (resolver, repo) = Build(Row(workload, PluginInstanceA));
        await using var _ = resolver;
        var first = await resolver.ResolveAsync(workload);

        await resolver.RetirePluginInstanceAsync(PluginInstanceA);
        repo.Remove(workload);
        await resolver.ForgetPluginInstanceAsync(PluginInstanceA);
        (await resolver.ResolveAsync(workload)).Should().BeNull();

        var terminating = Row(workload, PluginInstanceA);
        terminating.TransitionTo(
            WorkloadInstanceState.Terminating,
            WorkloadStateReason.Uninstalling,
            null,
            DateTimeOffset.UnixEpoch);
        repo.Add(terminating);
        (await resolver.ResolveAsync(workload)).Should().BeNull();

        repo.Add(Row(workload, PluginInstanceB));
        var replacement = await resolver.ResolveTargetAsync(workload);
        replacement.Should().NotBeNull();
        replacement!.Value.ModuleInstanceId.Should().Be(PluginInstanceB);
        replacement.Value.Sink.Should().NotBeSameAs(first);
    }

    [Fact]
    public async Task Retiring_a_never_resolved_instance_without_a_live_plugin_does_not_create_a_tombstone()
    {
        var workload = Guid.NewGuid();
        var (resolver, _) = Build(Row(workload, PluginInstanceA));
        await using var _ = resolver;

        await resolver.RetirePluginInstanceAsync(PluginInstanceA, blockFutureResolutions: false);

        (await resolver.ResolveAsync(workload)).Should().NotBeNull();
    }

    [Fact]
    public async Task Resolve_during_retire_does_not_leave_a_sink_cached_for_the_retired_generation()
    {
        var workload = Guid.NewGuid();
        var (resolver, _) = Build(Row(workload, PluginInstanceA));
        await using var _ = resolver;
        var beforeValue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.BeforeSinkValueForTesting = id =>
        {
            if (id == PluginInstanceA) { beforeValue.TrySetResult(); continueBuild.Task.GetAwaiter().GetResult(); }
        };

        var resolving = Task.Run(async () => await resolver.ResolveAsync(workload));
        await beforeValue.Task;
        await resolver.RetirePluginInstanceAsync(PluginInstanceA);
        continueBuild.SetResult();

        (await resolving).Should().BeNull();
        resolver.CachedSinkCount.Should().Be(0);
    }

    [Fact]
    public async Task Retiring_a_sink_disposes_its_inner_and_refuses_later_frames()
    {
        var inner = Substitute.For<IDeviceEventSink, IAsyncDisposable>();
        var sink = new LeasedWorkloadDeviceEventSink(inner);

        await sink.DeviceRemovedAsync("device", CancellationToken.None);
        await sink.DisposeAsync();
        await sink.DeviceRemovedAsync("device", CancellationToken.None);

        await inner.Received(1).DeviceRemovedAsync("device", CancellationToken.None);
        await ((IAsyncDisposable)inner).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task Retiring_a_sink_waits_for_an_in_flight_frame_before_disposing_its_inner()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = Substitute.For<IDeviceEventSink, IAsyncDisposable>();
        inner.DeviceRemovedAsync("device", CancellationToken.None).Returns(_ =>
        {
            entered.SetResult();
            return release.Task;
        });
        ((IAsyncDisposable)inner).DisposeAsync().Returns(_ =>
        {
            disposed.SetResult();
            return ValueTask.CompletedTask;
        });
        var sink = new LeasedWorkloadDeviceEventSink(inner);

        var frame = sink.DeviceRemovedAsync("device", CancellationToken.None);
        await entered.Task;
        var retirement = sink.DisposeAsync().AsTask();
        disposed.Task.IsCompleted.Should().BeFalse();
        release.SetResult();
        await Task.WhenAll(frame, retirement);

        disposed.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Leased_sink_preserves_source_timestamps_and_contributed_events()
    {
        var inner = Substitute.For<IDeviceEventSink, IAsyncDisposable, ISourceTimedDeviceStateSink>();
        var sink = new LeasedWorkloadDeviceEventSink(inner);
        var observedAt = DateTimeOffset.UtcNow;

        await ((ISourceTimedDeviceStateSink)sink).DeviceStateChangedAsync("source", "{}", observedAt, CancellationToken.None);

        await ((ISourceTimedDeviceStateSink)inner).Received(1).DeviceStateChangedAsync("source", "{}", observedAt, CancellationToken.None);
    }

    [Fact]
    public async Task An_application_workload_session_is_no_device_source_and_loses_no_telemetry_warning()
    {
        var log = new RecordingLoggerFactory();
        var bridge = Guid.NewGuid();
        var (resolver, _) = Build(log, Row(bridge, Guid.NewGuid(), pluginTypeId: "matter-bridge", workloadId: "matter-bridge"));
        await using var _ = resolver;

        (await resolver.ResolveTargetAsync(bridge)).Should().BeNull();
        (await resolver.FindStoppedOwnerAsync(bridge)).Should().BeNull();

        log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_row_for_any_other_session_still_warns_that_telemetry_is_lost()
    {
        var log = new RecordingLoggerFactory();
        var (resolver, _) = Build(log);
        await using var _ = resolver;

        (await resolver.ResolveTargetAsync(Guid.NewGuid())).Should().BeNull();

        log.Warnings.Should().ContainSingle().Which.Should().Contain("telemetry for this session is being lost");
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        public List<string> Warnings { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Recorder(Warnings);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

        private sealed class Recorder(List<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning) warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class StubWorkloadInstanceRepository(IEnumerable<WorkloadInstance> rows) : IWorkloadInstanceRepository
    {
        private readonly Dictionary<Guid, WorkloadInstance> _rows = rows.ToDictionary(r => r.Id);
        public List<Guid> LookedUp { get; } = new();
        public Func<Guid, Task>? BeforeRead { get; set; }

        public void Add(WorkloadInstance instance) => _rows[instance.Id] = instance;
        public void Remove(Guid id) => _rows.Remove(id);

        public async Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            LookedUp.Add(id);
            if (BeforeRead is not null) await BeforeRead(id);
            return _rows.GetValueOrDefault(id);
        }

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TestClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class NoOpOwnershipIndex : IPluginDeviceOwnershipIndex
    {
        public bool TryGet(Guid pluginInstanceId, string externalId, out OwnedDevice owned) { owned = default; return false; }
        public bool TryGetByLogicalId(Guid logicalDeviceId, out OwnedDevice owned) { owned = default; return false; }
        public bool TryGetSource(Guid logicalDeviceId, string externalId, out OwnedDevice owned) { owned = default; return false; }
        public void Upsert(string externalId, OwnedDevice owned) { }
        public void Remove(Guid pluginInstanceId, string externalId) { }
    }
}
