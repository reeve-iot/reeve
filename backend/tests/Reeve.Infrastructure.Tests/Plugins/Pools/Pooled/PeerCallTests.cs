using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PeerCallTests
{
    private const string BackgroundDone = "background-done";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_pooled_plugin_lists_its_peers_without_itself()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.Pooled("type-q", ("peer", "echo"));
        var inProcess = scene.InProcess("type-e", new FuncPeer((_, payload) => Task.FromResult(payload)));
        var lister = scene.Pooled("type-p", ("peer", "echo"), ("facade", "peers.list"), ("facade-arg", Args(background: true)), ("facade-gate", scene.Gate("list")));
        await scene.StartAsync(peer, "the peer to start");
        await scene.StartAsync(lister, "the lister to start");

        File.WriteAllText(scene.Gate("list"), "go");
        await Scene.WaitForLineAsync(lister, BackgroundDone, "the plugin to list its peers");

        var outcome = FacadeOutcome.Of(lister.Probe)[^1];
        outcome.Failed.Should().BeFalse(Scene.Text(lister));
        var listed = JsonSerializer.Deserialize<PeerPluginRef[]>(outcome.Json, JsonSerializerOptions.Web)!;
        listed.Should().BeEquivalentTo([new PeerPluginRef(peer.Id, "type-q"), new PeerPluginRef(inProcess, "type-e")]);
    }

    [Fact]
    public async Task A_pooled_plugin_calls_an_in_process_peer_and_gets_its_answer()
    {
        await using var scene = await Scene.StartAsync();
        scene.InProcess("type-e", new FuncPeer((_, payload) => Task.FromResult("pong:" + payload)));
        var caller = scene.Pooled("type-c", ("facade", "peers.invoke"), ("facade-arg", Args("type-e", "ping")));

        await scene.StartAsync(caller, "the caller to start and invoke its peer");

        var outcome = FacadeOutcome.Of(caller.Probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse(Scene.Text(caller));
        outcome.Json.Should().Be("\"pong:ping\"");
    }

    [Fact]
    public async Task An_in_process_plugin_calls_a_pooled_peer_and_the_peer_sees_the_callers_identity()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.Pooled("type-q", ("peer", "echo"));
        await scene.StartAsync(peer, "the peer to start");
        var callerId = scene.InProcess("type-caller", null);
        var access = scene.AccessOf(callerId);

        var answer = await Scene.Guarded(access.InvokeAsync("type-q", "hello"), "the pooled peer to answer the in-process caller");

        answer.Should().Be($"type-caller:{callerId:N}:hello");
    }

    [Fact]
    public async Task A_pooled_plugin_calls_a_pooled_peer()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.Pooled("type-q", ("peer", "echo"));
        await scene.StartAsync(peer, "the peer to start");
        var caller = scene.Pooled("type-c", ("facade", "peers.invoke"), ("facade-arg", Args("type-q", "x")));

        await scene.StartAsync(caller, "the caller to start and invoke its peer");

        var outcome = FacadeOutcome.Of(caller.Probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse(Scene.Text(caller));
        outcome.Json.Should().Be($"\"type-c:{caller.Id:N}:x\"");
    }

    [Fact]
    public async Task A_peer_that_hides_its_handler_is_not_callable()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.Pooled("type-q", ("peer", "hidden"));
        await scene.StartAsync(peer, "the peer to start");
        var caller = scene.Pooled("type-c", ("facade", "peers.invoke"), ("facade-arg", Args("type-q", "x")));

        await scene.StartAsync(caller, "the caller to start and invoke its peer");

        PluginCapabilities.Of<IPeerCallHandler>(peer.Instance.Plugin).Should().BeNull();
        var outcome = FacadeOutcome.Of(caller.Probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(PeerPluginNotAvailableException));
        outcome.Field("message").Should().Contain("type-q");
    }

    [Fact]
    public async Task Two_candidates_without_an_instance_id_are_ambiguous_and_an_instance_id_reaches_that_one()
    {
        await using var scene = await Scene.StartAsync();
        var first = scene.Pooled("type-q", ("peer", "echo"));
        var second = scene.Pooled("type-q", ("peer", "audit"));
        await scene.StartAsync(first, "the first peer to start");
        await scene.StartAsync(second, "the second peer to start");
        var ambiguous = scene.Pooled("type-c", ("facade", "peers.invoke"), ("facade-arg", Args("type-q", "x")));
        var chosen = scene.Pooled("type-d", ("facade", "peers.invoke"), ("facade-arg", Args("type-q", "x", second.Id)));

        await scene.StartAsync(ambiguous, "the ambiguous caller to start");
        await scene.StartAsync(chosen, "the caller that names an instance to start");

        var refusal = FacadeOutcome.Of(ambiguous.Probe).Should().ContainSingle().Which;
        refusal.Failed.Should().BeTrue();
        refusal.Field("type").Should().Be(nameof(PeerPluginAmbiguousException));
        refusal.Field("message").Should().StartWith("2 running instances");
        var answer = FacadeOutcome.Of(chosen.Probe).Should().ContainSingle().Which;
        answer.Failed.Should().BeFalse(Scene.Text(chosen));
        answer.Json.Should().Be("\"x\"");
    }

    [Fact]
    public async Task A_peer_that_throws_reaches_the_caller_as_a_peer_invoke_failure()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.Pooled("type-q", ("peer", "throw"));
        await scene.StartAsync(peer, "the peer to start");
        var caller = scene.Pooled("type-c", ("facade", "peers.invoke"), ("facade-arg", Args("type-q", "x")));

        await scene.StartAsync(caller, "the caller to start and invoke its peer");

        var outcome = FacadeOutcome.Of(caller.Probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(PeerInvokeException));
        outcome.Field("message").Should().Be("Peer 'type-q' failed to handle the call.");
    }

    [Fact]
    public async Task A_peer_call_loop_ends_at_the_depth_limit()
    {
        await using var scene = await Scene.StartAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var a = scene.Pooled(first, "type-a", ("peer", "relay=type-b"), ("relay-instance", second.ToString()));
        var b = scene.Pooled(second, "type-b", ("peer", "relay=type-a"), ("relay-instance", first.ToString()));
        await scene.StartAsync(a, "the first relay to start");
        await scene.StartAsync(b, "the second relay to start");
        var caller = scene.Pooled("type-c", ("facade", "peers.invoke"), ("facade-arg", Args("type-a", "loop")));
        var clocks = scene.Clocks();

        await scene.StartAsync(caller, "the loop to end at the depth limit");

        var outcome = FacadeOutcome.Of(caller.Probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(PeerInvokeException));
        outcome.Field("message").Should().Contain("depth limit (8)");
        scene.Clocks().Should().Equal(clocks);
        await scene.Audit.Received(1).WriteAsync(
            "peer-invoke", "plugin", Arg.Any<Guid?>(), Arg.Any<Guid?>(),
            Arg.Is<object?>(metadata => Outcome(metadata) == "depth-exceeded"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_plugin_calling_the_host_while_it_handles_a_peer_call_is_not_blocked_by_its_own_pending_invoke()
    {
        await using var scene = await Scene.StartAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var b = scene.Pooled(second, "type-b", ("peer", "relay=type-a"), ("relay-instance", first.ToString()));
        var a = scene.Pooled(first, "type-a", ("peer", "audit"), ("facade", "peers.invoke"), ("facade-arg", Args("type-b", "ring", background: true)), ("facade-gate", scene.Gate("ring")));
        await scene.StartAsync(b, "the relay to start");
        await scene.StartAsync(a, "the plugin to start");

        File.WriteAllText(scene.Gate("ring"), "go");
        await Scene.WaitForLineAsync(a, BackgroundDone, "the chain through the peer and back to the plugin to complete");

        var outcome = FacadeOutcome.Of(a.Probe)[^1];
        outcome.Failed.Should().BeFalse(Scene.Text(a));
        outcome.Json.Should().Be("\"ring\"");
        await a.Instance.Audit.Received(1).WriteAsync("fixture.peer", "fixture", Arg.Any<Guid?>(), Arg.Any<Guid?>(), Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_plugin_without_plugins_invoke_gets_null_and_is_still_callable()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.PooledWithoutInvoke("type-q", ("peer", "echo"), ("facade", "peers.has"));
        await scene.StartAsync(peer, "the peer to start");
        var callerId = scene.InProcess("type-caller", null);

        var answer = await Scene.Guarded(scene.AccessOf(callerId).InvokeAsync("type-q", "hi"), "the peer without the invoke grant to answer");

        FacadeOutcome.Of(peer.Probe).Should().ContainSingle().Which.Json.Should().Be("false");
        answer.Should().Be($"type-caller:{callerId:N}:hi");
    }

    [Fact]
    public async Task A_cancelled_peer_call_frees_the_pools_slot_though_the_peer_ignores_its_token()
    {
        await using var scene = await Scene.StartAsync(new PoolSessionOptions { MaxConcurrentInbound = 2 });
        var peer = scene.Pooled("type-q", ("peer", "block"), ("facade-gate", scene.Gate("block")));
        await scene.StartAsync(peer, "the peer to start");
        var callerId = scene.InProcess("type-caller", null);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var firstCall = scene.AccessOf(callerId).InvokeAsync("type-q", "x", ct: first.Token);
        var secondCall = scene.AccessOf(callerId).InvokeAsync("type-q", "y", ct: second.Token);

        try
        {
            await Scene.WaitForLineAsync(peer, "peer-entered", "the peer to enter its handler", count: 2, watched: [firstCall, secondCall]);
            var full = await Record.ExceptionAsync(() => scene.HealthAsync(peer));
            full.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.Busy, "both handler slots of the pool session are held by the blocked peer");

            await first.CancelAsync();
            await second.CancelAsync();
            await Scene.Observe(firstCall);
            await Scene.Observe(secondCall);
            await scene.EventuallyAnswersAsync(peer);
        }
        finally
        {
            await first.CancelAsync();
            await second.CancelAsync();
            File.WriteAllText(scene.Gate("block"), "go");
            await Scene.Observe(firstCall);
            await Scene.Observe(secondCall);
        }

        firstCall.IsCanceled.Should().BeTrue();
        secondCall.IsCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task A_handler_that_answers_null_is_refused_as_a_peer_failure()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.Pooled("type-q", ("peer", "null"));
        await scene.StartAsync(peer, "the peer to start");
        var callerId = scene.InProcess("type-caller", null);

        var call = async () => await Scene.Guarded(scene.AccessOf(callerId).InvokeAsync("type-q", "x"), "the peer to answer");

        var failure = await call.Should().ThrowAsync<PeerInvokeException>();
        failure.Which.Message.Should().Be("The peer handler answered nothing.");
    }

    [Fact]
    public async Task A_handler_that_cancels_itself_without_a_cancelled_token_is_a_generic_peer_failure_and_is_audited_as_failed()
    {
        await using var scene = await Scene.StartAsync();
        var peer = scene.Pooled("type-q", ("peer", "cancel"));
        await scene.StartAsync(peer, "the peer to start");
        var callerId = scene.InProcess("type-caller", null);

        var call = async () => await Scene.Guarded(scene.AccessOf(callerId).InvokeAsync("type-q", "x"), "the peer to answer");

        var failure = await call.Should().ThrowAsync<PeerInvokeException>();
        failure.Which.Message.Should().Be("Peer 'type-q' failed to handle the call.");
        await scene.Audit.Received(1).WriteAsync(
            "peer-invoke", "plugin", peer.Id, Arg.Any<Guid?>(),
            Arg.Is<object?>(metadata => Outcome(metadata) == "failed"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_peer_type_id_is_refused_before_the_facade_is_called(string pluginTypeId)
    {
        await using var scene = await Scene.StartAsync();
        await RefusesTypeIdAsync(scene, pluginTypeId);
    }

    [Fact]
    public async Task A_peer_type_id_longer_than_the_limit_is_refused_before_the_facade_is_called()
    {
        await using var scene = await Scene.StartAsync();
        await RefusesTypeIdAsync(scene, new string('t', 513));
    }

    private static async Task RefusesTypeIdAsync(Scene scene, string pluginTypeId)
    {
        var peers = Substitute.For<IPeerPluginInvoke>();
        var instance = scene.Rig.NewInstance();
        instance.Host.Has<IPeerPluginInvoke>().Returns(true);
        instance.Host.TryGet<IPeerPluginInvoke>().Returns(peers);
        instance.Bind();

        var call = async () => await scene.Rig.FromPoolAsync(
            PeerTargets.Invoke,
            new PeerInvokeRequest(instance.InstanceId, pluginTypeId, "x", null, 0),
            PoolPluginJson.Default.PeerInvokeRequest,
            PoolPluginJson.Default.PeerInvokeResponse);

        var failure = await call.Should().ThrowAsync<PoolCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        await peers.DidNotReceiveWithAnyArgs().InvokeAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(PeerCallDepth.Max + 1)]
    public async Task A_depth_outside_the_limit_is_refused_before_the_facade_is_called(int depth)
    {
        await using var scene = await Scene.StartAsync();
        var peers = Substitute.For<IPeerPluginInvoke>();
        var instance = scene.Rig.NewInstance();
        instance.Host.Has<IPeerPluginInvoke>().Returns(true);
        instance.Host.TryGet<IPeerPluginInvoke>().Returns(peers);
        instance.Bind();

        var call = async () => await scene.Rig.FromPoolAsync(
            PeerTargets.Invoke,
            new PeerInvokeRequest(instance.InstanceId, "type-q", "x", null, depth),
            PoolPluginJson.Default.PeerInvokeRequest,
            PoolPluginJson.Default.PeerInvokeResponse);

        var failure = await call.Should().ThrowAsync<PoolCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        await peers.DidNotReceiveWithAnyArgs().InvokeAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task The_depth_of_the_request_is_the_depth_the_facade_runs_at()
    {
        await using var scene = await Scene.StartAsync();
        var peers = Substitute.For<IPeerPluginInvoke>();
        var seen = -1;
        peers.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                seen = PeerCallDepth.Current;
                return Task.FromResult("done");
            });
        var instance = scene.Rig.NewInstance();
        instance.Host.Has<IPeerPluginInvoke>().Returns(true);
        instance.Host.TryGet<IPeerPluginInvoke>().Returns(peers);
        instance.Bind();

        var response = await Scene.Guarded(
            scene.Rig.FromPoolAsync(
                PeerTargets.Invoke,
                new PeerInvokeRequest(instance.InstanceId, "type-q", "x", null, 5),
                PoolPluginJson.Default.PeerInvokeRequest,
                PoolPluginJson.Default.PeerInvokeResponse),
            "the facade to answer the invoke");

        response.Result.Should().Be("done");
        seen.Should().Be(5);
    }

    private static string Args(string pluginTypeId = "", string payload = "", Guid? instanceId = null, bool background = false) =>
        JsonSerializer.Serialize(new { pluginTypeId, payload, instanceId, background }, JsonSerializerOptions.Web);

    private static string Outcome(object? metadata) =>
        metadata?.GetType().GetProperty("outcome")?.GetValue(metadata) as string ?? "";

    private sealed class FuncPeer(Func<PeerCallContext, string, Task<string>> handle) : IPeerCallHandler
    {
        public bool ExposesPeerCalls => true;

        public Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct) => handle(caller, payload);
    }

    private sealed record Peer(Guid Id, PooledRig.RigInstance Instance, ProbeFile Probe);

    private sealed class Scene : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly List<Entry> entries = [];
        private readonly List<Peer> started = [];
        private readonly Gates gates = new();
        private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();

        private Scene(PooledRig rig)
        {
            Rig = rig;
            manager.GetPeerCallableInstances().Returns(_ => Snapshot());
            manager.GetPluginTypeId(Arg.Any<Guid>()).Returns(call => TypeOf(call.Arg<Guid>()));
        }

        public PooledRig Rig { get; }

        public IPluginAuditSink Audit { get; } = Substitute.For<IPluginAuditSink>();

        public static async Task<Scene> StartAsync(PoolSessionOptions? options = null) => new(await PooledRig.StartAsync(options));

        public string Gate(string name) => gates.Path(name);

        public Peer Pooled(string typeId, params (string Key, string Value)[] config) => Pooled(Guid.NewGuid(), typeId, config);

        public Peer PooledWithoutInvoke(string typeId, params (string Key, string Value)[] config) =>
            Pooled(Guid.NewGuid(), typeId, false, config);

        public Peer Pooled(Guid id, string typeId, params (string Key, string Value)[] config) => Pooled(id, typeId, true, config);

        public async Task StartAsync(Peer peer, string waitedFor)
        {
            lock (gate)
            {
                started.Add(peer);
            }

            try
            {
                await peer.Instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(Guard);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"The test waited {Guard.TotalSeconds:0} s for {waitedFor}; the probe holds: {Text(peer)}");
            }
        }

        public Guid InProcess(string typeId, IPeerCallHandler? handler)
        {
            var id = Guid.NewGuid();
            lock (gate)
            {
                entries.Add(new Entry(id, typeId, () => handler));
            }

            return id;
        }

        public PluginPeerInvokeAccess AccessOf(Guid instanceId) => new(instanceId, manager, Audit);

        public static async Task<T> Guarded<T>(Task<T> task, string waitedFor)
        {
            try
            {
                return await task.WaitAsync(Guard);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"The test waited {Guard.TotalSeconds:0} s for {waitedFor}.");
            }
        }

        public Task<PluginHealthReport> HealthAsync(Peer peer) =>
            Rig.Pair.A.CallAsync(
                LifecycleTargets.Health,
                new InstanceRef(peer.Id),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.PluginHealthReport,
                null,
                null,
                CancellationToken.None);

        public async Task EventuallyAnswersAsync(Peer peer)
        {
            using var deadline = new CancellationTokenSource(Guard);
            while (true)
            {
                try
                {
                    await HealthAsync(peer);
                    return;
                }
                catch (PoolCallException exception) when (exception.Code == PoolCallCodes.Busy)
                {
                    if (deadline.IsCancellationRequested)
                    {
                        throw new TimeoutException($"The test waited {Guard.TotalSeconds:0} s for the pool to free the slots of the cancelled peer calls; the probe holds: {Text(peer)}");
                    }

                    await Task.Yield();
                }
            }
        }

        public static async Task WaitForLineAsync(Peer peer, string line, string waitedFor, int count = 1, Task[]? watched = null)
        {
            try
            {
                var reached = peer.Probe.WaitForLineAsync(line, count);
                var finished = await Task.WhenAny([reached, .. watched ?? []]).WaitAsync(Guard);
                if (finished != reached)
                {
                    await finished;
                    throw new InvalidOperationException($"A call that was to wait for {waitedFor} ended early; the probe holds: {Text(peer)}");
                }

                await reached;
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"The test waited {Guard.TotalSeconds:0} s for {waitedFor}; the probe holds: {Text(peer)}");
            }
        }

        public static string Text(Peer peer) => string.Join(" | ", peer.Probe.Lines());

        public DateTimeOffset[] Clocks() => [Rig.Time.GetUtcNow(), Rig.HostTime.GetUtcNow(), Rig.Pair.TimeB.GetUtcNow()];

        public async ValueTask DisposeAsync()
        {
            Peer[] running;
            lock (gate)
            {
                running = [.. started];
            }

            try
            {
                gates.ReleaseAll();
                var failures = new List<Exception>();
                foreach (var peer in running.Reverse())
                {
                    try
                    {
                        await peer.Instance.Plugin.DisposeAsync().AsTask().WaitAsync(Guard);
                    }
                    catch (Exception exception)
                    {
                        failures.Add(exception);
                    }
                }

                if (failures.Count > 0)
                {
                    throw new AggregateException("A peer failed to dispose.", failures);
                }
            }
            finally
            {
                try
                {
                    await Rig.DisposeAsync();
                }
                finally
                {
                    gates.Dispose();
                }
            }
        }

        public static async Task Observe(Task task)
        {
            try
            {
                await task.WaitAsync(Guard);
            }
            catch (Exception)
            {
            }
        }

        private Peer Pooled(Guid id, string typeId, bool grantInvoke, (string Key, string Value)[] config)
        {
            var probe = Rig.NewProbe();
            var instance = Rig.NewInstance(id, [.. config, ("probe", probe.Path)]);
            if (grantInvoke)
            {
                instance.Host.Has<IPeerPluginInvoke>().Returns(true);
                instance.Host.TryGet<IPeerPluginInvoke>().Returns(new PluginPeerInvokeAccess(id, manager, Audit));
            }

            lock (gate)
            {
                entries.Add(new Entry(id, typeId, () => PluginCapabilities.Of<IPeerCallHandler>(instance.Plugin)));
            }

            return new Peer(id, instance, probe);
        }

        private IReadOnlyCollection<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> Snapshot()
        {
            lock (gate)
            {
                return entries
                    .Select(entry => (entry.Id, entry.TypeId, Handler: entry.Handler()))
                    .Where(entry => entry.Handler is { ExposesPeerCalls: true })
                    .Select(entry => (entry.Id, entry.TypeId, entry.Handler!))
                    .ToList();
            }
        }

        private string? TypeOf(Guid instanceId)
        {
            lock (gate)
            {
                return entries.FirstOrDefault(entry => entry.Id == instanceId)?.TypeId;
            }
        }

        private sealed class Gates : IDisposable
        {
            private readonly string directory = Directory.CreateTempSubdirectory("pool-gate-").FullName;
            private readonly List<string> paths = [];

            public string Path(string name)
            {
                var path = System.IO.Path.Combine(directory, name);
                paths.Add(path);
                return path;
            }

            public void ReleaseAll()
            {
                foreach (var path in paths.Where(path => !File.Exists(path)))
                {
                    File.WriteAllText(path, "released by the test");
                }
            }

            public void Dispose() => Directory.Delete(directory, true);
        }

        private sealed record Entry(Guid Id, string TypeId, Func<IPeerCallHandler?> Handler);
    }
}
