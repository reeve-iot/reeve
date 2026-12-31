using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class WorkloadAnswerPathTests
{
    private const string Pool = "pool-a";
    private const string Type = "fixture.plugin";
    private const string Command = "test.command";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Started = new(2020, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider clock = new();

    [Theory]
    [InlineData(1, 16)]
    [InlineData(3, 16)]
    public async Task The_frames_of_a_workload_are_delivered_at_once_while_commands_hold_every_place(int instances, int commandsPerInstance)
    {
        var grains = new ParkingGrains();
        var proxies = Proxies(grains, instances, out var ids);
        var commands = ids
            .SelectMany(id => Enumerable.Range(0, commandsPerInstance).Select(_ => CommandTo(proxies, id)))
            .ToList();
        var ingestor = Ingestor<IAdapterTelemetryIngestor>(proxies, ids[0]);
        var frames = Ingestor<IAdapterDataFrameIngestor>(proxies, ids[0]);

        try
        {
            var state = ingestor.IngestDeviceStateAsync(StateOf("lamp"));
            var discovered = ingestor.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage("lamp", "Acme"));
            var data = frames.IngestAdapterDataFrameAsync("acme", "{}");

            await Task.WhenAll(state, discovered, data).WaitAsync(HangGuard);

            grains.Frames.Select(call => call.Target).Should().BeEquivalentTo(AdapterTargets.State, AdapterTargets.Discovered, AdapterTargets.DataFrame);
            grains.Frames.Single(call => call.Target == AdapterTargets.State).Incarnation.Should().Be(7);
            commands.Should().OnlyContain(command => !command.IsCompleted);
        }
        finally
        {
            grains.Release();
        }

        await Task.WhenAll(commands).WaitAsync(HangGuard);
    }

    [Theory]
    [InlineData(1, 16)]
    [InlineData(2, 32)]
    public async Task Commands_whose_answers_wait_behind_state_frames_all_complete(int instances, int awaitedBeforeTheFramesAreRead)
    {
        const int CommandsPerInstance = 20;
        var workload = new Workload(awaitedBeforeTheFramesAreRead);
        var poolGate = new GatedPoolCaller(new Backend(workload), clock);
        var grains = new PluginProcess(poolGate);
        var proxies = Proxies(grains, instances, out var ids);
        foreach (var id in ids)
        {
            grains.Add(id);
            workload.Connect(id, Ingestor<IAdapterTelemetryIngestor>(proxies, id), clock);
        }

        var commands = ids
            .SelectMany(id => Enumerable.Range(0, CommandsPerInstance).Select(_ => CommandTo(proxies, id)))
            .ToList();

        await Task.WhenAll(commands).WaitAsync(HangGuard);
        await workload.DisposeAsync().AsTask().WaitAsync(HangGuard);

        foreach (var id in ids)
        {
            grains.StatesOf(id).Should().NotBeEmpty().And.Equal(workload.StatesSentBy(id));
        }
    }

    private static DeviceStateMessage StateOf(string device) => new(device, new Dictionary<string, object>());

    private static T Ingestor<T>(PooledProxies proxies, Guid instance)
        where T : class =>
        PluginCapabilities.Of<T>(proxies.Find(instance)!.Plugin)!;

    private static Task<PoolEmpty> CommandTo(PooledProxies proxies, Guid instance) =>
        ((IPooledInstance)proxies.Find(instance)!.Plugin).CallAsync(
            Command,
            new InstanceRef(instance),
            PoolPluginJson.Default.InstanceRef,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            CancellationToken.None);

    private PooledProxies Proxies(IPoolGrains grains, int count, out List<Guid> ids)
    {
        var bindings = new PooledBindings();
        var factory = PooledFactories.FactoriesOver(bindings, clock)
            .Create(Type, "1.0.0", new PluginBuildRef.InDirectory("/plugins/Plugin.dll"), PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var clients = Substitute.For<IPoolClients>();
        clients.For(Pool).Returns(new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>()));
        var callers = new GrainPoolCallers(clients, bindings, "backend-test", clock, _ => grains);
        var proxies = new PooledProxies(registry, () => callers, new FixedPluginConfig(), clock);
        ids = [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid())];
        proxies.Apply(Pool, new PoolObserved("build", [.. ids.Select(id => new ObservedInstance(id, 7, Running()))], ObservationStamps.Fixed));
        return proxies;
    }

    private static InstanceState.Running Running() =>
        new(
            [InstanceContracts.AdapterTelemetry, InstanceContracts.AdapterDataFrames],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(InstanceHealthStatus.Healthy, null, Started),
            7);

    private static CallResult Done() => new CallResult.Ok(Encoding.UTF8.GetBytes("{}"));

    private sealed class ParkingGrains : IPoolGrains
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<PoolCall> Frames { get; } = new();

        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => Task.CompletedTask;

        public async Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken)
        {
            if (call.Target == Command)
            {
                await release.Task;
            }
            else
            {
                Frames.Enqueue(call);
            }

            return Done();
        }

        public void Release() => release.TrySetResult();
    }

    private sealed class PluginProcess(IPoolCaller gate) : IPoolGrains
    {
        private readonly ConcurrentDictionary<Guid, Plugin> plugins = new();

        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => Task.CompletedTask;

        public void Add(Guid instance)
        {
            var calls = new HostCalls(new HostCallIdentity(instance, Guid.NewGuid(), PoolOwners.Instance(instance), true), gate);
            plugins[instance] = new Plugin(calls, new PoolWorkloadCommandSender(instance, calls), new ConcurrentQueue<string>());
        }

        public IEnumerable<string> StatesOf(Guid instance) => plugins[instance].States;

        public async Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken)
        {
            var instance = ((PoolCallRoute.Instance)route).InstanceId;
            var plugin = plugins[instance];
            if (call.Target == Command)
            {
                await plugin.Workload.SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("set", Guid.NewGuid(), "{}"), TimeSpan.FromSeconds(20), cancellationToken);
                return Done();
            }

            var message = JsonSerializer.Deserialize(call.Payload.Span, PoolPluginJson.Default.AdapterMessageRequest)!.Message;
            var state = message.Deserialize(AdapterProtocolJsonContext.Default.DeviceStateMessage)!;
            await plugin.Calls.OrderedAsync(
                BaselineTargets.DeviceEvent,
                new InstanceRef(instance),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty,
                cancellationToken);
            plugin.States.Enqueue(state.ExternalId);
            return Done();
        }

        private sealed record Plugin(HostCalls Calls, IWorkloadCommandSender Workload, ConcurrentQueue<string> States);
    }

    private sealed class Backend(Workload workload) : IPoolCaller
    {
        public async Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            if (request is not WorkloadsSendAwaitRequest send)
            {
                return (TResponse)(object)new PoolEmpty();
            }

            var command = send.Command.Deserialize(AdapterProtocolJsonContext.Default.AdapterCommand)!;
            var response = await workload.SendAsync(send.InstanceId, command.CorrelationId);
            return (TResponse)(object)new WorkloadAwaitResponse(
                PluginAbstractions.WorkloadCommandAwaitOutcome.Completed,
                JsonSerializer.SerializeToElement(response, AdapterProtocolJsonContext.Default.AdapterCommandResponse));
        }
    }

    private sealed class Workload(int heldUntil) : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly InProcessWorkloadCommandAwaiter awaiter = new();
        private readonly Dictionary<Guid, Session> sessions = [];
        private readonly List<(Guid Instance, Guid Correlation)> held = [];
        private bool answering;

        public void Connect(Guid instance, IAdapterTelemetryIngestor ingestor, TimeProvider time)
        {
            var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
            resolver.ResolveTargetAsync(instance, Arg.Any<CancellationToken>())
                .Returns(new ValueTask<WorkloadIngestionTarget?>(new WorkloadIngestionTarget(null!, instance, "acme", "bridge")));
            var router = Substitute.For<IPluginDataFrameRouter>();
            router.IsInstanceLoaded(instance).Returns(true);
            router.ResolveIngestor(instance).Returns(ingestor);
            var sink = new DevicePipelineWorkloadSessionSink(
                resolver,
                Substitute.For<IWorkloadDiscoveryCandidateSink>(),
                NullLogger<DevicePipelineWorkloadSessionSink>.Instance,
                router,
                time,
                awaiter);
            var states = new AdapterSessionStates(instance);
            states.SnapshotGoesTo(ingestor);
            sessions[instance] = new Session(sink, states);
        }

        public IEnumerable<string> StatesSentBy(Guid instance) => sessions[instance].Sent;

        public async Task<AdapterCommandResponse> SendAsync(Guid instance, Guid correlation)
        {
            using var waiter = awaiter.RegisterWaiter(instance, correlation);
            lock (gate)
            {
                Receive(instance, correlation);
            }

            return await waiter.Completion;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var session in sessions.Values)
            {
                await session.CloseAsync();
            }
        }

        private void Receive(Guid instance, Guid correlation)
        {
            if (answering)
            {
                sessions[instance].State();
                sessions[instance].Answer(correlation);
                return;
            }

            held.Add((instance, correlation));
            if (held.Count < heldUntil)
            {
                return;
            }

            answering = true;
            foreach (var session in held.GroupBy(command => command.Instance))
            {
                sessions[session.Key].State();
                sessions[session.Key].State();
                foreach (var command in session)
                {
                    sessions[session.Key].Answer(command.Correlation);
                }
            }
        }

        private sealed class Session
        {
            private readonly Channel<Func<ValueTask>> socket = Channel.CreateUnbounded<Func<ValueTask>>();
            private readonly DevicePipelineWorkloadSessionSink sink;
            private readonly AdapterSessionStates states;
            private readonly Task reading;

            public Session(DevicePipelineWorkloadSessionSink sink, AdapterSessionStates states)
            {
                this.sink = sink;
                this.states = states;
                reading = Task.Run(ReadAsync);
            }

            public List<string> Sent { get; } = [];

            public void State()
            {
                var device = $"lamp-{Sent.Count}";
                Sent.Add(device);
                socket.Writer.TryWrite(() => sink.OnDeviceStateAsync(states, StateOf(device)));
            }

            public void Answer(Guid correlation) =>
                socket.Writer.TryWrite(() => sink.OnCommandResponseAsync(states.WorkloadInstanceId, new AdapterCommandResponse(correlation, true)));

            public Task CloseAsync()
            {
                socket.Writer.TryComplete();
                return reading;
            }

            private async Task ReadAsync()
            {
                await foreach (var frame in socket.Reader.ReadAllAsync())
                {
                    await frame();
                }
            }
        }
    }
}
