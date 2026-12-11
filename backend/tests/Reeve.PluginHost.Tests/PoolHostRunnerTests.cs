using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginHost.Tests.Types;
using Reeve.PluginHost.Types;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolHostRunnerTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private const int HeartbeatSeconds = 5;
    private static readonly Guid ReplicaId = Guid.Parse("6f0c1d3e-2b4a-4c5d-8e7f-0a1b2c3d4e5f");
    private static readonly PoolHostArguments Arguments = new("default", ReplicaId, "7", "8");

    [Fact]
    public async Task The_hello_carries_the_build_the_pool_and_the_replica()
    {
        await using var rig = new Rig();
        PoolHello? received = null;

        var run = rig.Start(CancellationToken.None);
        var result = await rig.AcceptAsync(PoolBuild.Current, hello =>
        {
            received = hello;
            return null;
        });

        result.Accepted.Should().BeTrue();
        received.Should().Be(new PoolHello(PoolBuild.Current, "default", ReplicaId, Environment.ProcessId));
        await rig.CloseHostAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Ping_answers_with_the_process_id_and_the_build()
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);

        var response = await host.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse);

        response.Should().Be(new PoolPingResponse(Environment.ProcessId, PoolBuild.Current));
        await rig.CloseHostAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Shutdown_answers_and_the_runner_returns_zero()
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);

        var response = await host.CallAsync(PoolTargets.Shutdown, new PoolShutdown(null), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty);
        await rig.CloseHostAsync();

        response.Should().NotBeNull();
        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task A_refused_handshake_returns_three()
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None);

        var result = await rig.AcceptAsync("another-build", _ => null);

        result.Refusal.Should().Be(PoolRefusals.BuildMismatch);
        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.HandshakeRefused);
    }

    [Fact]
    public async Task The_host_closing_its_streams_returns_four()
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);

        await rig.CloseHostAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task Silence_from_the_host_returns_four()
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);

        await rig.PoolTime.WhenTimerCreated(TimeSpan.FromSeconds(HeartbeatSeconds * 3));
        rig.PoolTime.Advance(TimeSpan.FromSeconds(HeartbeatSeconds * 3));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task A_cancelled_token_returns_zero()
    {
        await using var rig = new Rig();
        using var cancellation = new CancellationTokenSource();
        var run = rig.Start(cancellation.Token);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);

        await cancellation.CancelAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(31)]
    public async Task An_ack_with_a_heartbeat_out_of_range_returns_four(int heartbeatSeconds)
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None);

        await rig.WriteAckAsync(new PoolHelloAck(true, PoolBuild.Current, null, heartbeatSeconds));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task Instances_are_stopped_and_disposed_before_the_runner_returns_when_the_session_is_lost()
    {
        await using var rig = new Rig();
        var probe = rig.NewProbe();
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);
        await StartFixtureInstanceAsync(host, probe);

        await rig.CloseHostAsync();

        (await run.WaitAsync(TimeSpan.FromSeconds(60))).Should().Be(PoolHostExitCodes.SessionLost);
        probe.Lines().Should().Contain(["started " + Environment.ProcessId, "stopped", "disposed"]);
    }

    [Fact]
    public async Task Instances_are_stopped_and_disposed_before_the_runner_returns_after_a_shutdown_request()
    {
        await using var rig = new Rig();
        var probe = rig.NewProbe();
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);
        await StartFixtureInstanceAsync(host, probe);

        await host.CallAsync(PoolTargets.Shutdown, new PoolShutdown(null), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty);
        await rig.CloseHostAsync();

        (await run.WaitAsync(TimeSpan.FromSeconds(60))).Should().Be(PoolHostExitCodes.Ok);
        probe.Lines().Should().Contain(["stopped", "disposed"]);
    }

    [Fact]
    public async Task A_teardown_that_never_returns_ends_the_process_at_the_exit_bound_with_the_session_lost_code()
    {
        await using var rig = new Rig();
        var probe = rig.NewProbe();
        var release = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);
        await StartFixtureInstanceAsync(host, probe, ("stop", "ok"), ("dispose", "wait:" + release));

        try
        {
            await rig.CloseHostAsync();
            await probe.WaitForLineAsync("disposing").WaitAsync(HangGuard);
            await rig.BoundTime.WhenTimerCreated(PoolDeadlines.SessionEndExit).WaitAsync(HangGuard);
            rig.BoundTime.Advance(PoolDeadlines.SessionEndExit - TimeSpan.FromMilliseconds(1));

            rig.Exits.Should().BeEmpty();

            rig.BoundTime.Advance(TimeSpan.FromMilliseconds(1));

            rig.Exits.Should().Equal(PoolHostExitCodes.SessionLost);
            run.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await File.WriteAllTextAsync(release, "go");
        }

        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_blocked_observable_callback_does_not_keep_the_process_past_the_exit_bound()
    {
        await using var rig = new Rig();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var meter = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));
        var gauge = meter.CreateObservableGauge("blocked", () =>
        {
            entered.Set();
            release.Wait();
            return 1;
        });
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);
        await host.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse);

        var tick = Task.CompletedTask;
        try
        {
            await rig.PoolTime.WhenPeriodicTimerCreated().WaitAsync(HangGuard);
            tick = Task.Run(() => rig.PoolTime.Advance(MetricsWireLimits.FlushInterval));
            (await Task.Run(() => entered.Wait(HangGuard)).WaitAsync(HangGuard)).Should().BeTrue("the observable callback was entered");
            await rig.CloseHostAsync();
            await rig.BoundTime.WhenTimerCreated(PoolDeadlines.SessionEndExit).WaitAsync(HangGuard);

            rig.Exits.Should().BeEmpty();

            rig.BoundTime.Advance(PoolDeadlines.SessionEndExit);

            rig.Exits.Should().Equal(PoolHostExitCodes.SessionLost);
            run.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.Set();
        }

        await tick.WaitAsync(HangGuard);
        await run.WaitAsync(HangGuard);
        GC.KeepAlive(gauge);
    }

    [Fact]
    public async Task After_a_requested_shutdown_the_exit_bound_ends_the_process_with_zero()
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);
        await host.CallAsync(PoolTargets.Shutdown, new PoolShutdown(null), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty);
        await rig.CloseHostAsync();
        await run.WaitAsync(HangGuard);

        rig.BoundTime.Advance(PoolDeadlines.SessionEndExit);

        rig.Exits.Should().Equal(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task A_runner_that_returned_leaves_the_bound_armed_for_what_its_owner_still_disposes()
    {
        await using (var armed = new Rig())
        {
            var run = armed.Start(CancellationToken.None);
            await armed.AcceptAsync(PoolBuild.Current, _ => null);
            await armed.CloseHostAsync();
            await run.WaitAsync(HangGuard);

            armed.BoundTime.Advance(PoolDeadlines.SessionEndExit);

            armed.Exits.Should().Equal(PoolHostExitCodes.SessionLost);
        }

        await using var disposed = new Rig();
        var disposedRun = disposed.Start(CancellationToken.None);
        await disposed.AcceptAsync(PoolBuild.Current, _ => null);
        await disposed.CloseHostAsync();
        await disposedRun.WaitAsync(HangGuard);
        disposed.Bound.Dispose();

        disposed.BoundTime.Advance(PoolDeadlines.SessionEndExit);

        disposed.Exits.Should().BeEmpty();
    }

    private static async Task StartFixtureInstanceAsync(PoolSession host, ProbeFile probe, params (string Key, string Value)[] settings)
    {
        var config = new Dictionary<string, string> { ["probe"] = probe.Path };
        foreach (var (key, value) in settings)
        {
            config[key] = value;
        }

        var id = Guid.NewGuid();
        var request = new CreateInstanceRequest(id, Guid.NewGuid(), config, new ScopeGrant("pool-fixture", PoolFixtureAssemblies.PathOf("PluginForPool"), "sha", "replica-1", [], true, [], 0, [], null, 10_000, null));
        await host.CallAsync(LifecycleTargets.Create, request, PoolPluginJson.Default.CreateInstanceRequest, PoolPluginJson.Default.CreateInstanceResponse);
        await host.CallAsync(LifecycleTargets.Start, new InstanceRef(id), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.StartInstanceResponse);
    }

    private sealed class ObservedTimeProvider : FakeTimeProvider
    {
        private readonly object gate = new();
        private readonly List<TimeSpan> created = [];
        private readonly List<(TimeSpan Due, TaskCompletionSource Signal)> waiting = [];
        private readonly TaskCompletionSource periodicTimerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WhenPeriodicTimerCreated() => periodicTimerCreated.Task;

        public Task WhenTimerCreated(TimeSpan dueTime)
        {
            lock (gate)
            {
                if (created.Contains(dueTime))
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((dueTime, signal));
                return signal.Task;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (callback.Method.DeclaringType?.FullName?.StartsWith("System.Threading.PeriodicTimer", StringComparison.Ordinal) == true)
            {
                periodicTimerCreated.TrySetResult();
            }

            lock (gate)
            {
                created.Add(dueTime);
                foreach (var entry in waiting.Where(entry => entry.Due == dueTime))
                {
                    entry.Signal.TrySetResult();
                }
            }

            return timer;
        }
    }

    [Fact]
    public async Task Every_endpoint_set_is_registered_after_the_instance_handlers_with_the_session_and_the_instances()
    {
        await using var rig = new Rig();
        var first = new RecordingEndpoints("test.first");
        var second = new RecordingEndpoints("test.second");
        var run = rig.Start(CancellationToken.None, [first, second]);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);

        await host.CallAsync(first.Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty);
        await host.CallAsync(second.Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty);

        first.Registrations.Should().Be(1);
        second.Registrations.Should().Be(1);
        first.InstanceHandlersWereRegistered.Should().BeTrue();
        second.InstanceHandlersWereRegistered.Should().BeTrue();
        first.Instances.Should().BeSameAs(second.Instances);
        first.Session.Should().BeSameAs(second.Session);
        await rig.CloseHostAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_ready_marker_is_gone_when_the_run_fails_after_the_acceptance()
    {
        using var directory = new Files.FilesTestDirectory();
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        await using var streams = new DuplexStreams();
        var endpoints = new FailingEndpoints(marker.Path);
        var runner = new PoolHostRunner(new FakeTimeProvider(), NullLoggerFactory.Instance, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: true, [endpoints], readyMarker: marker);
        var run = runner.RunOnceAsync(streams.AInput, streams.AOutput, "garage", ReplicaId, CancellationToken.None);

        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, HeartbeatSeconds, _ => null, new FakeTimeProvider(), CancellationToken.None).WaitAsync(HangGuard);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(HangGuard));
        endpoints.MarkerExistedWhenItFailed.Should().BeTrue("the marker is written when the session is accepted");
        File.Exists(marker.Path).Should().BeFalse("the run failed");
    }

    private sealed class FailingEndpoints(string markerPath) : IPoolInstanceEndpoints
    {
        public bool MarkerExistedWhenItFailed { get; private set; }

        public void Register(PoolSession session, PoolInstanceHost instances)
        {
            MarkerExistedWhenItFailed = File.Exists(markerPath);
            throw new InvalidOperationException("registration failed");
        }
    }

    private sealed class RecordingEndpoints(string target) : IPoolInstanceEndpoints
    {
        public string Target { get; } = target;
        public int Registrations { get; private set; }
        public bool InstanceHandlersWereRegistered { get; private set; }
        public PoolSession? Session { get; private set; }
        public PoolInstanceHost? Instances { get; private set; }

        public void Register(PoolSession session, PoolInstanceHost instances)
        {
            Registrations++;
            Session = session;
            Instances = instances;
            InstanceHandlersWereRegistered = Throws(() => session.Handle(LifecycleTargets.Create, PoolPluginJson.Default.CreateInstanceRequest, PoolPluginJson.Default.CreateInstanceResponse, (_, _, _) => throw new InvalidOperationException()));
            session.Handle(Target, PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, (_, _, _) => Task.FromResult(new PoolEmpty()));
        }

        private static bool Throws(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }
    }

    [Fact]
    public async Task The_runner_registers_the_type_host_and_gives_type_endpoint_sets_its_own_instance_host()
    {
        await using var rig = new Rig();
        var run = rig.Start(CancellationToken.None, typeEndpointSets: [new TypeProbeEndpoints()]);
        await rig.AcceptAsync(PoolBuild.Current, _ => null);
        await using var host = rig.StartHostSession(CancellationToken.None);
        var grant = new ScopeGrant("pool-fixture", PoolFixtureAssemblies.PathOf("PluginForPool"), "sha", "replica-1", [], true, [], 0, [], null, 10_000, null);
        var instanceId = Guid.NewGuid();
        var bindingId = Guid.NewGuid();
        var meta = new Dictionary<string, string> { [PoolRequestMeta.Binding] = bindingId.ToString("N") };
        var empty = PoolProtocolJson.Default.PoolEmpty;
        await host.CallAsync(
            LifecycleTargets.Create,
            new CreateInstanceRequest(instanceId, Guid.NewGuid(), new Dictionary<string, string>(), grant),
            PoolPluginJson.Default.CreateInstanceRequest,
            PoolPluginJson.Default.CreateInstanceResponse);

        await host.CallAsync(ScopeTargets.Open, new OpenScopeRequest(bindingId, Guid.NewGuid(), grant), PoolPluginJson.Default.OpenScopeRequest, empty);
        var known = await host.CallAsync(
            TypeProbeEndpoints.KnowsInstance, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, TypeProbeJson.Default.ProbeAnswer, null, meta);
        var unknown = await host.CallAsync(
            TypeProbeEndpoints.KnowsInstance, new InstanceRef(Guid.NewGuid()), PoolPluginJson.Default.InstanceRef, TypeProbeJson.Default.ProbeAnswer, null, meta);
        await host.CallAsync(ScopeTargets.Release, new TypeReleaseRequest("pool-fixture"), PoolPluginJson.Default.TypeReleaseRequest, empty);
        await host.CallAsync(ScopeTargets.Close, new ScopeRef(bindingId), PoolPluginJson.Default.ScopeRef, empty);

        known.Text.Should().Be("True");
        unknown.Text.Should().Be("False");
        await rig.CloseHostAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_broken_pipe_after_the_handshake_ends_as_session_lost()
    {
        await using var streams = new DuplexStreams();
        var input = new FailingReadStream(streams.AInput);
        var runner = new PoolHostRunner(new FakeTimeProvider(), NullLoggerFactory.Instance, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: false);
        var run = runner.RunAsync(input, streams.AOutput, Arguments, CancellationToken.None);
        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, HeartbeatSeconds, _ => null, new FakeTimeProvider(), CancellationToken.None);

        await using var host = new PoolSession(streams.BInput, streams.BOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        _ = host.RunAsync(CancellationToken.None);
        await host.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse);

        input.Fail();

        (await run.WaitAsync(TimeSpan.FromSeconds(60))).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task The_pipe_entry_logs_a_refused_handshake_at_error()
    {
        await using var streams = new DuplexStreams();
        var logs = new RecordingLoggerFactory();
        var runner = new PoolHostRunner(new FakeTimeProvider(), logs, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: false);
        var run = runner.RunAsync(streams.AInput, streams.AOutput, Arguments, CancellationToken.None);

        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "another-build", HeartbeatSeconds, _ => null, new FakeTimeProvider(), CancellationToken.None).WaitAsync(HangGuard);

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.HandshakeRefused);
        logs.Entries.Should().ContainSingle(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error)
            .Which.Message.Should().Contain(PoolRefusals.BuildMismatch);
    }

    [Fact]
    public async Task The_pipe_entry_logs_a_failed_handshake_at_error()
    {
        await using var streams = new DuplexStreams();
        var logs = new RecordingLoggerFactory();
        var runner = new PoolHostRunner(new FakeTimeProvider(), logs, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: false);
        var run = runner.RunAsync(streams.AInput, streams.AOutput, Arguments, CancellationToken.None);

        await streams.BOutput.DisposeAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
        logs.Entries.Should().ContainSingle(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error)
            .Which.Message.Should().Contain(PoolRefusals.HandshakeClosed);
    }

    [Fact]
    public async Task A_single_run_reports_a_refusal_and_logs_nothing()
    {
        await using var streams = new DuplexStreams();
        var logs = new RecordingLoggerFactory();
        var runner = new PoolHostRunner(new FakeTimeProvider(), logs, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: false);
        var run = runner.RunOnceAsync(streams.AInput, streams.AOutput, "garage", ReplicaId, CancellationToken.None);

        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, HeartbeatSeconds, _ => "pool_already_connected", new FakeTimeProvider(), CancellationToken.None).WaitAsync(HangGuard);

        var result = await run.WaitAsync(HangGuard);
        result.Should().Be(new PoolHostRun(PoolHostExitCodes.HandshakeRefused, false, "pool_already_connected", PoolBuild.Current));
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_shutdown_with_a_reason_ends_with_exit_code_0_and_keeps_the_reason()
    {
        await using var streams = new DuplexStreams();
        var runner = new PoolHostRunner(new FakeTimeProvider(), NullLoggerFactory.Instance, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: false);
        var run = runner.RunOnceAsync(streams.AInput, streams.AOutput, "garage", ReplicaId, CancellationToken.None);
        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, HeartbeatSeconds, _ => null, new FakeTimeProvider(), CancellationToken.None).WaitAsync(HangGuard);
        await using var host = new PoolSession(streams.BInput, streams.BOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        _ = host.RunAsync(CancellationToken.None);

        await host.CallAsync(PoolTargets.Shutdown, new PoolShutdown("its token was rotated"), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty).WaitAsync(HangGuard);
        await streams.BOutput.DisposeAsync();

        var result = await run.WaitAsync(HangGuard);
        result.ExitCode.Should().Be(PoolHostExitCodes.Ok);
        result.SessionAccepted.Should().BeTrue();
        result.ShutdownReason.Should().Be("its token was rotated");
    }

    [Fact]
    public async Task A_single_run_reports_an_accepted_session_that_ended()
    {
        await using var streams = new DuplexStreams();
        var logs = new RecordingLoggerFactory();
        var runner = new PoolHostRunner(new FakeTimeProvider(), logs, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: false);
        var run = runner.RunOnceAsync(streams.AInput, streams.AOutput, "garage", ReplicaId, CancellationToken.None);
        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, HeartbeatSeconds, _ => null, new FakeTimeProvider(), CancellationToken.None).WaitAsync(HangGuard);

        await streams.BOutput.DisposeAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(new PoolHostRun(PoolHostExitCodes.SessionLost, true, null));
    }

    [Fact]
    public async Task The_pipe_mode_logs_nothing_when_its_handshake_is_accepted()
    {
        await using var streams = new DuplexStreams();
        var logs = new RecordingLoggerFactory();
        var runner = new PoolHostRunner(new FakeTimeProvider(), logs, new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null), connectsFromOutside: false);
        var run = runner.RunAsync(streams.AInput, streams.AOutput, Arguments, CancellationToken.None);
        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, HeartbeatSeconds, _ => null, new FakeTimeProvider(), CancellationToken.None).WaitAsync(HangGuard);
        await using var host = new PoolSession(streams.BInput, streams.BOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        _ = host.RunAsync(CancellationToken.None);
        await host.CallAsync(PoolTargets.Shutdown, new PoolShutdown(null), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty).WaitAsync(HangGuard);
        await streams.BOutput.DisposeAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
        logs.Entries.Where(entry => entry.Category == typeof(PoolHostRunner).FullName).Should().BeEmpty();
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly DuplexStreams streams = new();
        private readonly CancellationTokenSource hostShutdown = new();
        private readonly List<ProbeFile> probes = [];
        private Task<int>? run;

        public Rig()
        {
            Bound = new PoolExitBound(BoundTime, Exits.Enqueue, Error);
        }

        public ObservedTimeProvider PoolTime { get; } = new();
        public ObservedTimeProvider BoundTime { get; } = new();
        public ConcurrentQueue<int> Exits { get; } = new();
        public StringWriter Error { get; } = new();
        public PoolExitBound Bound { get; }
        public FakeTimeProvider HostTime { get; } = new();

        public ProbeFile NewProbe()
        {
            var probe = new ProbeFile();
            probes.Add(probe);
            return probe;
        }

        public Task<int> Start(CancellationToken cancellationToken, IReadOnlyList<IPoolInstanceEndpoints>? endpointSets = null, IReadOnlyList<IPoolTypeEndpoints>? typeEndpointSets = null)
        {
            var runner = new PoolHostRunner(PoolTime, NullLoggerFactory.Instance, Bound, connectsFromOutside: false, endpointSets, typeEndpointSets);
            run = runner.RunAsync(streams.AInput, streams.AOutput, Arguments, cancellationToken);
            return run;
        }

        public Task<PoolHandshakeResult> AcceptAsync(string hostBuild, Func<PoolHello, string?> admit) =>
            PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, hostBuild, HeartbeatSeconds, admit, HostTime, CancellationToken.None);

        public async Task WriteAckAsync(PoolHelloAck ack) =>
            await PoolFrameCodec.WriteAsync(streams.BOutput, PoolProtocolJson.ToFrame(PoolFrameKind.HelloAck, ack, PoolProtocolJson.Default.PoolHelloAck), CancellationToken.None);

        public PoolSession StartHostSession(CancellationToken cancellationToken)
        {
            var session = new PoolSession(streams.BInput, streams.BOutput, new PoolSessionOptions(), HostTime, NullLogger.Instance);
            _ = session.RunAsync(CancellationTokenSource.CreateLinkedTokenSource(hostShutdown.Token, cancellationToken).Token);
            return session;
        }

        public async Task CloseHostAsync()
        {
            await hostShutdown.CancelAsync();
            await streams.BOutput.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await hostShutdown.CancelAsync();
            if (run is not null)
            {
                await streams.BOutput.DisposeAsync();
                await run.WaitAsync(HangGuard);
            }

            Bound.Dispose();
            await streams.DisposeAsync();
            hostShutdown.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }
    }
}
