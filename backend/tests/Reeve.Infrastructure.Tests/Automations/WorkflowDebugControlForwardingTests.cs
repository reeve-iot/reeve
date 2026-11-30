using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Xunit;

using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Debug;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDebugControlForwardingTests
{
    private static IServiceScopeFactory EmptyScopeFactory()
    {
        var services = new ServiceCollection();
        var storeName = System.Guid.NewGuid().ToString("N");
        services.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase(storeName));
        services.AddWorkflowContextOver(storeName);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static IWorkflowMetrics CreateMetrics() => new ReeveWorkflowMetrics(new DomainMetrics(new NoOpMeterFactory()));

    private static readonly WorkflowClusterSignalChannels Channels = new()
    {
        RestartCancel = ClusterChannels.WorkflowRestartCancel,
        DebugCommands = ClusterChannels.WorkflowDebugCommands,
        DebugBreakpoints = ClusterChannels.WorkflowDebugBreakpoints
    };

    private static WorkflowDebugSessionService CreateService(
        RecordingClusterSignal? signal,
        string replicaId)
        => CreateServiceWith(EmptyScopeFactory(), signal, replicaId,
            Substitute.For<ReeveWorkflow.Debug.IWorkflowDebugNotifier>());

    private sealed class RecordingClusterSignal : IWorkflowClusterSignal
    {
        public List<(string Channel, Guid Id, string? Payload)> Published { get; } = [];

        public bool PeerHoldsTheRun { get; init; }

        public async Task PublishAsync(
            string channel, Guid id, string? payload = null, CancellationToken cancellationToken = default)
        {
            Published.Add((channel, id, payload));
            if (PeerHoldsTheRun && channel == Channels.DebugCommands)
                await DeliverAsync(Channels.DebugCommandAcks, id, payload);
        }

        private readonly List<(string Channel, Func<Guid, string?, CancellationToken, Task> Handler)> handlers = [];

        public IDisposable Subscribe(string channel, Func<Guid, string?, CancellationToken, Task> handler)
        {
            handlers.Add((channel, handler));
            return new NoSubscription();
        }

        public async Task DeliverAsync(string channel, Guid id, string? payload)
        {
            foreach (var (subscribed, handler) in handlers.Where(h => h.Channel == channel))
                await handler(id, payload, CancellationToken.None);
        }

        private sealed class NoSubscription : IDisposable
        {
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task Resume_for_session_owned_elsewhere_is_published_to_the_cross_replica_channel()
    {
        var bus = new RecordingClusterSignal { PeerHoldsTheRun = true };
        var (scopeFactory, dbName) = CreateScopeFactory(NewProvider());
        var svc = CreateServiceWith(scopeFactory, bus, replicaId: "replica-A");
        var sessionId = SeedSession(dbName, WorkflowDebugSessionStatus.Paused);

        var result = await svc.ResumeAsync(sessionId);

        result.Outcome.Should().Be(WorkflowDebugCommandOutcome.Applied);
        bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.WorkflowDebugCommands);
        var msg = bus.Published.Single(p => p.Channel == ClusterChannels.WorkflowDebugCommands);
        msg.Id.Should().Be(sessionId, "the channel is keyed by the session the command is for");
        WorkflowDebugSignalPayload.TryReadCommand(msg.Payload, out var command).Should().BeTrue();
        command.Should().Be(WorkflowDebugCommand.Resume);
    }

    [Fact]
    public async Task Resume_that_no_replica_confirms_is_answered_Unconfirmed()
    {
        var bus = new RecordingClusterSignal();
        var (scopeFactory, dbName) = CreateScopeFactory(NewProvider());
        var clock = new ParkingClock();
        var svc = CreateServiceWith(scopeFactory, bus, replicaId: "replica-A", commandAckTimeoutSeconds: 1, clock: clock);
        var sessionId = SeedSession(dbName, WorkflowDebugSessionStatus.Paused);

        var resume = svc.ResumeAsync(sessionId);
        await clock.UntilParkedAsync(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await resume.WaitAsync(TimeSpan.FromSeconds(30));

        result.Outcome.Should().Be(WorkflowDebugCommandOutcome.Unconfirmed,
            "a command sent and never confirmed is not reported as taken effect");
    }

    [Fact]
    public async Task Resume_for_a_session_that_is_not_paused_is_refused_and_nothing_is_published()
    {
        var bus = new RecordingClusterSignal { PeerHoldsTheRun = true };
        var (scopeFactory, dbName) = CreateScopeFactory(NewProvider());
        var svc = CreateServiceWith(scopeFactory, bus, replicaId: "replica-A");
        var sessionId = SeedSession(dbName, WorkflowDebugSessionStatus.Running);

        var result = await svc.ResumeAsync(sessionId);

        result.Outcome.Should().Be(WorkflowDebugCommandOutcome.WrongState);
        result.Status.Should().Be(WorkflowDebugSessionStatus.Running);
        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_broadcasts_a_Kill_before_removing_the_session()
    {
        var bus = new RecordingClusterSignal { PeerHoldsTheRun = true };
        var (scopeFactory, dbName) = CreateScopeFactory(NewProvider());
        var clock = new ParkingClock();
        var svc = CreateServiceWith(scopeFactory, bus, replicaId: "replica-A", killWaitTimeoutSeconds: 1, clock: clock);
        var (sessionId, _) = SeedBoundSession(dbName);

        var delete = svc.DeleteAsync(sessionId);
        await clock.UntilParkedAsync(1);
        await clock.AdvanceUntilAsync(delete, TimeSpan.FromSeconds(1));

        var kill = bus.Published
            .Where(p => p.Channel == ClusterChannels.WorkflowDebugCommands && p.Id == sessionId)
            .FirstOrDefault(p =>
                WorkflowDebugSignalPayload.TryReadCommand(p.Payload, out var c) && c == WorkflowDebugCommand.Kill);
        kill.Should().NotBe(default, "Delete must broadcast a Kill command to reach the owning replica");
    }

    [Fact]
    public async Task Received_command_unblocks_the_locally_owned_pause_with_the_right_command()
    {
        var svc = CreateService(signal: null, replicaId: "owner");
        var sessionId = System.Guid.NewGuid();

        var waiting = svc.WaitForCommandAsync(sessionId, CancellationToken.None);
        waiting.IsCompleted.Should().BeFalse("the engine is paused waiting for a control command");

        var applied = svc.ApplyControlMessage(sessionId, WorkflowDebugCommand.Resume);

        applied.Should().BeTrue("the owning replica holds the TCS and must apply the forwarded command");
        var command = await waiting;
        command.Should().Be(WorkflowDebugCommand.Resume,
            "the paused engine must observe exactly the command the remote UI sent");
    }

    [Fact]
    public void Received_command_for_a_session_not_owned_here_is_a_noop()
    {
        var svc = CreateService(signal: null, replicaId: "not-owner");

        var applied = svc.ApplyControlMessage(System.Guid.NewGuid(), WorkflowDebugCommand.Kill);

        applied.Should().BeFalse("a non-owning replica must NOT fabricate a phantom orphan TCS");
    }

    [Fact]
    public async Task Received_command_from_a_PEER_reaches_the_paused_engine_over_the_wire()
    {
        var bus = new RecordingClusterSignal();
        var svc = CreateService(bus, replicaId: "replica-A");
        var sessionId = System.Guid.NewGuid();
        var waiting = svc.WaitForCommandAsync(sessionId, CancellationToken.None);

        await bus.DeliverAsync(
            ClusterChannels.WorkflowDebugCommands, sessionId,
            WorkflowDebugSignalPayload.Write(WorkflowDebugCommand.Resume));

        (await waiting).Should().Be(WorkflowDebugCommand.Resume);
    }

    [Fact]
    public async Task SetBreakpoints_for_run_owned_elsewhere_is_published_to_the_breakpoint_channel()
    {
        var bus = new RecordingClusterSignal();

        var backend = new InMemoryObjectStorageBackend();
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        var (scopeFactory, dbName) = CreateScopeFactory(provider);

        var svc = CreateServiceWith(scopeFactory, bus, replicaId: "replica-A");

        var (sessionId, executionLogId) = SeedBoundSession(dbName);

        await svc.SetBreakpointsAsync(sessionId, ["n1", "n2"]);

        bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.WorkflowDebugBreakpoints);
        var bpMsg = bus.Published[0];
        bpMsg.Id.Should().Be(executionLogId, "the channel is keyed by the run whose hook must change");
        WorkflowDebugSignalPayload.TryReadNodeIds(bpMsg.Payload, out var nodeIds).Should().BeTrue();
        nodeIds.Should().BeEquivalentTo(new[] { "n1", "n2" },
            "a replacement set and never a delta, so a receiver that missed one message is not left behind");

        svc.ApplyBreakpointMessage(executionLogId, ["n1"])
            .Should().BeFalse("SetBreakpoints on a non-owning replica must not register a phantom local hook");
    }

    [Fact]
    public async Task SetBreakpoints_does_not_publish_when_session_is_not_yet_bound()
    {
        var bus = new RecordingClusterSignal();

        var backend = new InMemoryObjectStorageBackend();
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        var (scopeFactory, dbName) = CreateScopeFactory(provider);

        var svc = CreateServiceWith(scopeFactory, bus, replicaId: "replica-A");

        var sessionId = SeedUnboundSession(dbName);

        await svc.SetBreakpointsAsync(sessionId, ["n1"]);

        bus.Published.Should().NotContain(p => p.Channel == ClusterChannels.WorkflowDebugBreakpoints,
            "an unbound session has no in-flight run to update cross-replica");
    }

    [Fact]
    public async Task Received_breakpoint_update_changes_the_locally_owned_live_hook()
    {
        var backend = new InMemoryObjectStorageBackend();
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        var (scopeFactory, _) = CreateScopeFactory(provider);
        var notifier = Substitute.For<ReeveWorkflow.Debug.IWorkflowDebugNotifier>();

        var svc = CreateServiceWith(scopeFactory, signal: null, replicaId: "owner", notifier: notifier);

        var sessionId = System.Guid.NewGuid();
        var executionLogId = System.Guid.NewGuid();

        var hook = new WorkflowDebugHook(
            sessionId, executionLogId, [], svc, notifier, CreateMetrics(),
            NullLogger<WorkflowDebugSessionService>.Instance);
        svc.RegisterExecutionHook(executionLogId, hook);

        var beforeUpdate = hook.OnNodeAsync("newBp", EmptyInputs, EmptyOutputs, CancellationToken.None);
        beforeUpdate.IsCompleted.Should().BeTrue("with no breakpoint set, the engine must not pause on this node");
        await beforeUpdate;

        var applied = svc.ApplyBreakpointMessage(executionLogId, ["newBp"]);

        applied.Should().BeTrue("the owning replica holds the live hook and must apply the forwarded update");

        using var cts = new CancellationTokenSource();
        var afterUpdate = hook.OnNodeAsync("newBp", EmptyInputs, EmptyOutputs, cts.Token);
        afterUpdate.IsCompleted.Should().BeFalse(
            "the live hook picked up the forwarded breakpoint, so the engine now parks on this node");

        cts.Cancel();
        var act = async () => await afterUpdate;
        await act.Should().ThrowAsync<OperationCanceledException>(
            "the run reached the pause for the newly-forwarded breakpoint and was cancelled out of it");
    }

    [Fact]
    public void Received_breakpoint_update_for_a_run_not_owned_here_is_a_noop()
    {
        var svc = CreateService(signal: null, replicaId: "not-owner");

        var applied = svc.ApplyBreakpointMessage(System.Guid.NewGuid(), ["n1"]);

        applied.Should().BeFalse("a non-owning replica must NOT fabricate a phantom live hook");
    }

    private static readonly IReadOnlyDictionary<string, object?> EmptyInputs =
        new Dictionary<string, object?>();

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> EmptyOutputs =
        new Dictionary<string, IReadOnlyDictionary<string, object?>>();

    private static (IServiceScopeFactory scopeFactory, string dbName) CreateScopeFactory(IObjectStorageProvider provider)
    {
        var dbName = System.Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddWorkflowContextOver(dbName);
        services.AddScoped(_ => provider);
        services.AddScoped(_ => Substitute.For<IAuditWriter>());
        return (services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), dbName);
    }

    private static IObjectStorageProvider NewProvider() =>
        TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());

    private static WorkflowDebugSessionService CreateServiceWith(
        IServiceScopeFactory scopeFactory,
        RecordingClusterSignal? signal,
        string replicaId,
        ReeveWorkflow.Debug.IWorkflowDebugNotifier? notifier = null,
        int commandAckTimeoutSeconds = 5,
        int killWaitTimeoutSeconds = 30,
        TimeProvider? clock = null)
    {
        return new WorkflowDebugSessionService(
            scopeFactory,
            notifier ?? Substitute.For<ReeveWorkflow.Debug.IWorkflowDebugNotifier>(),
            CreateMetrics(),
            Substitute.For<IWorkflowAuditSink>(),
            new ScopedBlobStore(scopeFactory),
            Options.Create(new ReeveWorkflow.Debug.WorkflowDebugOptions
            {
                CommandAckTimeoutSeconds = commandAckTimeoutSeconds,
                KillWaitTimeoutSeconds = killWaitTimeoutSeconds
            }),
            NullLogger<WorkflowDebugSessionService>.Instance,
            clock,
            clusterSignal: signal,
            channels: signal is null ? null : Channels);
    }

    private sealed class ScopedBlobStore(IServiceScopeFactory scopeFactory) : IWorkflowDebugBlobStore
    {
        public async Task PutBytesAsync(string key, byte[] content, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            await Storage(scope).PutBytesAsync(key, content, options: null, cancellationToken);
        }

        public async Task<byte[]?> GetBytesAsync(string key, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            return await Storage(scope).GetBytesAsync(key, cancellationToken);
        }

        public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            await Storage(scope).DeleteAsync(key, cancellationToken);
        }

        private static Reeve.PluginAbstractions.ObjectStorage.IObjectStorage Storage(IServiceScope scope) =>
            scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("workflow-debug");
    }

    private static ReeveDbContext OpenDb(string dbName) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options);

    private static (System.Guid sessionId, System.Guid executionLogId) SeedBoundSession(string dbName)
    {
        var sessionId = System.Guid.NewGuid();
        var executionLogId = System.Guid.NewGuid();
        using var db = OpenDb(dbName);
        var session = new WorkflowDebugSession(sessionId, System.Guid.NewGuid(), System.Guid.NewGuid(), DateTimeOffset.UtcNow);
        session.BindToExecution(executionLogId, DateTimeOffset.UtcNow);
        db.WorkflowStore().WorkflowDebugSessions.Add(session);
        db.SaveBoth();
        return (sessionId, executionLogId);
    }

    private static System.Guid SeedSession(string dbName, WorkflowDebugSessionStatus status)
    {
        var sessionId = System.Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var session = new WorkflowDebugSession(sessionId, System.Guid.NewGuid(), System.Guid.NewGuid(), now);
        session.BindToExecution(System.Guid.NewGuid(), now);
        if (status is WorkflowDebugSessionStatus.Running or WorkflowDebugSessionStatus.Paused)
            session.Transition(WorkflowDebugSessionStatus.Running, now);
        if (status == WorkflowDebugSessionStatus.Paused)
            session.Transition(WorkflowDebugSessionStatus.Paused, now);
        using var db = OpenDb(dbName);
        db.WorkflowStore().WorkflowDebugSessions.Add(session);
        db.SaveBoth();
        return sessionId;
    }

    private static System.Guid SeedUnboundSession(string dbName)
    {
        var sessionId = System.Guid.NewGuid();
        using var db = OpenDb(dbName);
        db.WorkflowStore().WorkflowDebugSessions.Add(
            new WorkflowDebugSession(sessionId, System.Guid.NewGuid(), System.Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.SaveBoth();
        return sessionId;
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly System.Collections.Generic.List<Meter> _meters = [];
        public Meter Create(MeterOptions options)
        {
            var m = new Meter(options.Name, options.Version);
            _meters.Add(m);
            return m;
        }
        public void Dispose()
        {
            foreach (var m in _meters) m.Dispose();
        }
    }
}
