using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Cluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolWideOutputPluginLocatorTests
{
    private const string Type = "pool-fixture";

    private static readonly PluginHealthReport Healthy = new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

    [Fact]
    public void The_local_instances_and_the_reachable_remote_ones_are_listed()
    {
        var local = Guid.NewGuid();
        var remote = Guid.NewGuid();
        var calls = new ScriptedCalls();

        var found = Locator(calls, [Entry(local, calls)], ScriptedObservations.Running(remote, Type, InstanceContracts.Output)).GetOutputPlugins();

        found.Select(entry => entry.InstanceId).Should().Equal(local, remote);
        calls.Asked.Should().Equal((remote, LifecycleTargets.Health));
    }

    [Fact]
    public void An_instance_the_silo_runs_itself_is_neither_listed_twice_nor_called()
    {
        var local = Guid.NewGuid();
        var calls = new ScriptedCalls();

        var found = Locator(calls, [Entry(local, calls)], ScriptedObservations.Running(local, Type, InstanceContracts.Output)).GetOutputPlugins();

        found.Select(entry => entry.InstanceId).Should().Equal(local);
        calls.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData(PluginCallCodes.InstanceUnknown)]
    [InlineData(PoolCallCodes.SessionEnded)]
    [InlineData(PoolCallCodes.DeadlineExceeded)]
    [InlineData(PluginCallCodes.PluginFailed)]
    public void A_remote_instance_whose_call_fails_is_left_out_and_the_others_are_listed(string code)
    {
        var gone = Guid.NewGuid();
        var alive = Guid.NewGuid();
        var calls = new ScriptedCalls { Answer = id => id == gone ? throw new PoolCallException(code, "gone") : Healthy };

        var found = Locator(
            calls,
            [],
            ScriptedObservations.Running(gone, Type, InstanceContracts.Output),
            ScriptedObservations.Running(alive, Type, InstanceContracts.Output)).GetOutputPlugins();

        found.Select(entry => entry.InstanceId).Should().Equal(alive);
    }

    [Fact]
    public void A_pool_whose_supervisor_cannot_be_asked_refuses_the_whole_call()
    {
        var failure = new PoolCallException(PoolCallCodes.SessionEnded, "The pool supervisor could not be reached.");
        var locator = new PoolWideOutputPluginLocator(new ScriptedLocal([]), Type, new FailingObservations(failure), new ScriptedCalls());

        var list = () => locator.GetOutputPlugins();

        list.Should().Throw<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public void An_instance_that_does_not_run_or_is_of_another_type_or_has_no_output_is_not_asked_about()
    {
        var calls = new ScriptedCalls();
        var observed = new[]
        {
            new ObservedInstance(Guid.NewGuid(), 1, new InstanceState.Starting()),
            new ObservedInstance(Guid.NewGuid(), 1, new InstanceState.Stopping()),
            new ObservedInstance(Guid.NewGuid(), 1, new InstanceState.Stopped()),
            new ObservedInstance(Guid.NewGuid(), 1, new InstanceState.Failed(new Fault("code", "message", new Dictionary<string, string>()))),
            ScriptedObservations.Running(Guid.NewGuid(), "another-type", InstanceContracts.Output),
            ScriptedObservations.Running(Guid.NewGuid(), Type, InstanceContracts.Input),
        };

        var found = Locator(calls, [], observed).GetOutputPlugins();

        found.Should().BeEmpty();
        calls.Asked.Should().BeEmpty();
    }

    [Fact]
    public void The_type_of_an_instance_is_matched_without_regard_to_case()
    {
        var remote = Guid.NewGuid();
        var calls = new ScriptedCalls();

        var found = Locator(calls, [], ScriptedObservations.Running(remote, "POOL-Fixture", InstanceContracts.Output)).GetOutputPlugins();

        found.Select(entry => entry.InstanceId).Should().Equal(remote);
    }

    [Fact]
    public void A_remote_instance_with_a_sink_is_a_sink_and_one_without_is_only_an_output()
    {
        var sink = Guid.NewGuid();
        var output = Guid.NewGuid();
        var calls = new ScriptedCalls();

        var found = Locator(
            calls,
            [],
            ScriptedObservations.Running(sink, Type, InstanceContracts.Output, InstanceContracts.NotificationSink),
            ScriptedObservations.Running(output, Type, InstanceContracts.Output)).GetOutputPlugins().ToDictionary(entry => entry.InstanceId, entry => entry.Plugin);

        found[sink].Should().BeAssignableTo<INotificationSink>();
        found[output].Should().NotBeAssignableTo<INotificationSink>();
    }

    [Fact]
    public async Task A_notification_to_a_remote_sink_is_sent_to_its_instance_through_the_envelope()
    {
        var remote = Guid.NewGuid();
        var calls = new ScriptedCalls();
        var found = Locator(calls, [], ScriptedObservations.Running(remote, Type, InstanceContracts.Output, InstanceContracts.NotificationSink)).GetOutputPlugins();
        var userId = Guid.NewGuid();

        await ((INotificationSink)found.Single().Plugin).SendNotificationAsync("title", "message", "warning", userId);

        calls.Sent.Should().Equal((remote, SinkTargets.Notify, new NotifyRequest(remote, "title", "message", "warning", userId)));
    }

    [Fact]
    public async Task A_failed_notification_to_a_remote_sink_keeps_the_code_of_the_call()
    {
        var remote = Guid.NewGuid();
        var calls = new ScriptedCalls();
        var found = Locator(calls, [], ScriptedObservations.Running(remote, Type, InstanceContracts.Output, InstanceContracts.NotificationSink)).GetOutputPlugins();
        calls.Answer = _ => throw new PoolCallException(PoolCallCodes.DeadlineExceeded, "late");

        var send = () => ((INotificationSink)found.Single().Plugin).SendNotificationAsync("title", "message");

        (await send.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_remote_instance_is_started_and_stopped_by_the_pool_only()
    {
        var calls = new ScriptedCalls();
        var plugin = Locator(calls, [], ScriptedObservations.Running(Guid.NewGuid(), Type, InstanceContracts.Output)).GetOutputPlugins().Single().Plugin;

        var start = () => plugin.StartAsync(CancellationToken.None);
        var stop = () => plugin.StopAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>();
        await stop.Should().ThrowAsync<InvalidOperationException>();
        plugin.GetHealth().Should().Be(Healthy);
    }

    private static PoolWideOutputPluginLocator Locator(ScriptedCalls calls, IReadOnlyList<(Guid InstanceId, IOutputPlugin Plugin)> local, params ObservedInstance[] observed)
    {
        var observations = new ScriptedObservations();
        observations.Report(observed);
        return new PoolWideOutputPluginLocator(new ScriptedLocal(local), Type, observations, calls);
    }

    private static (Guid InstanceId, IOutputPlugin Plugin) Entry(Guid instanceId, ScriptedCalls calls) =>
        (instanceId, new RemoteOutputPlugin(instanceId, calls, Healthy));

    private sealed class ScriptedLocal(IReadOnlyList<(Guid InstanceId, IOutputPlugin Plugin)> entries) : IOutputPluginLocator
    {
        public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() => entries;
    }

    private sealed class FailingObservations(Exception failure) : IPoolObservations
    {
        public Task<PoolObserved> ObserveAsync(CancellationToken cancellationToken) => Task.FromException<PoolObserved>(failure);
    }

    private sealed class ScriptedCalls : IInstanceCalls
    {
        private readonly List<(Guid, string)> asked = [];
        private readonly List<(Guid, string, object?)> sent = [];

        public Func<Guid, object?> Answer { get; set; } = _ => Healthy;

        public IReadOnlyList<(Guid InstanceId, string Target)> Asked
        {
            get
            {
                lock (asked)
                {
                    return [.. asked.Where(entry => entry.Item2 == LifecycleTargets.Health)];
                }
            }
        }

        public IReadOnlyList<(Guid InstanceId, string Target, object? Request)> Sent
        {
            get
            {
                lock (asked)
                {
                    return [.. sent.Where(entry => entry.Item2 != LifecycleTargets.Health)];
                }
            }
        }

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            Guid instanceId,
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            TimeSpan? deadline,
            CancellationToken cancellationToken)
        {
            lock (asked)
            {
                asked.Add((instanceId, target));
                sent.Add((instanceId, target, request));
            }

            try
            {
                return Task.FromResult(Answered<TResponse>(instanceId, target));
            }
            catch (PoolCallException exception)
            {
                return Task.FromException<TResponse>(exception);
            }
        }

        private TResponse Answered<TResponse>(Guid instanceId, string target) =>
            target == LifecycleTargets.Health || typeof(TResponse) == typeof(PluginHealthReport)
                ? (TResponse)Answer(instanceId)!
                : Plain<TResponse>(instanceId);

        private TResponse Plain<TResponse>(Guid instanceId)
        {
            _ = Answer(instanceId);
            return (TResponse)(object)new PoolEmpty();
        }
    }
}
