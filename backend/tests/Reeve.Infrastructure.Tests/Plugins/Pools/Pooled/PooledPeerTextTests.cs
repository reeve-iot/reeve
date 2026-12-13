using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPeerTextTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private const string Source = "dev-1";

    private static readonly InstanceCapabilities Everything = new(
        [InstanceContracts.Input, InstanceContracts.InputTypedCommands, InstanceContracts.InputRedescribe, InstanceContracts.Output, InstanceContracts.NotificationSink],
        new InstanceFacts(null, null, null, null, null, null));

    [Fact]
    public async Task An_unknown_redescribe_kind_is_cut_in_the_failure_message()
    {
        var kind = new string('k', 100_000);
        await using var rig = await Rig.StartAsync(new RedescribeAnswer(kind, null, null, null, null));

        var redescribe = async () => await rig.Input.RedescribeDeviceAsync(Source, new RedescribeOptions(), CancellationToken.None);

        var failure = await redescribe.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Message.Should().Contain(PoolCallLimits.CutMessage(kind)).And.NotContain(kind);
        failure.Which.Message.Length.Should().BeLessThan(PoolCallLimits.MaxErrorMessageLength + 100);
    }

    [Theory]
    [InlineData(RedescribeAnswer.Unreachable)]
    [InlineData(RedescribeAnswer.NotSupported)]
    public async Task A_redescribe_reason_is_cut_to_the_limit(string kind)
    {
        var reason = new string('r', 100_000);
        await using var rig = await Rig.StartAsync(new RedescribeAnswer(kind, null, null, null, reason));

        var result = await rig.Input.RedescribeDeviceAsync(Source, new RedescribeOptions(), CancellationToken.None);

        var cut = result switch
        {
            RedescribeResult.Unreachable unreachable => unreachable.Reason,
            RedescribeResult.NotSupported notSupported => notSupported.Reason,
            _ => throw new InvalidOperationException("Unexpected result."),
        };
        cut.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task A_health_message_of_the_start_and_of_a_later_read_is_cut_to_the_limit()
    {
        var message = new string('h', 100_000);
        await using var rig = await Rig.StartAsync(new RedescribeAnswer(RedescribeAnswer.NotOwner, null, null, null, null), health: message);

        var atStart = rig.Plugin.GetHealth();
        await rig.Plugin.HealthSettled.WaitAsync(HangGuard);
        var afterRead = rig.Plugin.GetHealth();

        atStart.Message.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        afterRead.Message.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task The_channel_results_of_a_test_notification_are_cut_to_the_limit()
    {
        var text = new string('c', 100_000);
        await using var rig = await Rig.StartAsync(
            new RedescribeAnswer(RedescribeAnswer.NotOwner, null, null, null, null),
            notification: new TestNotifyResponse([new NotificationChannelResult(text, false, text)]));

        var results = await rig.Sink.TestNotificationAsync("title", "message", null, null, CancellationToken.None);

        var result = results.Should().ContainSingle().Subject;
        result.ChannelName.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        result.ErrorMessage.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(PooledPlugin plugin, PooledInputPlugin input, INotificationSink sink)
        {
            Plugin = plugin;
            Input = input;
            Sink = sink;
        }

        public PooledPlugin Plugin { get; }

        public PooledInputPlugin Input { get; }

        public INotificationSink Sink { get; }

        public static async Task<Rig> StartAsync(RedescribeAnswer redescribe, string? health = null, TestNotifyResponse? notification = null)
        {
            var caller = new AnsweringCaller(redescribe, new PluginHealthReport(PluginHealthStatus.Healthy, health, DateTimeOffset.UnixEpoch), notification ?? new TestNotifyResponse([]));
            var replicas = new FixedReplicas(new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, caller, CancellationToken.None));
            var plugin = new PooledPlugin(
                Guid.NewGuid(),
                "pool-fixture",
                PoolFixtureAssemblies.PathOf("PluginForPool"),
                null,
                PooledFactories.MinimalDeclaration,
                InertTypeVerification.Instance,
                PooledFactories.Hashes,
                InertFileOffers.Instance,
                new Dictionary<string, string>(),
                PoolHostFakes.Create().Host,
                replicas,
                FixedPoolAssignments.Placing("pool-fixture"),
                new PoolCalls(() => replicas, TestPoolLaunches.Child()),
                new PooledBindings(),
                TimeProvider.System,
                PooledEgressParts.WithoutGates,
                NullLoggerFactory.Instance,
                TimeSpan.FromSeconds(3),
                PooledTestBudgets.Defaults,
                new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
                10_000);
            await plugin.StartAsync(CancellationToken.None);
            return new Rig(
                plugin,
                plugin.TryGetCapability<IInputPlugin>() as PooledInputPlugin ?? throw new InvalidOperationException("The plugin exposes no input."),
                plugin.TryGetCapability<INotificationSink>() ?? throw new InvalidOperationException("The plugin exposes no sink."));
        }

        public async ValueTask DisposeAsync()
        {
            await Plugin.DisposeAsync();
        }
    }

    private sealed class FixedReplicas(PoolReplica replica) : IPoolReplicas
    {
        public List<(PoolReplicaId ReplicaId, string Reason)> Abandoned { get; } = [];

        public void Abandon(PoolReplicaId replicaId, string reason) => Abandoned.Add((replicaId, reason));

        public PoolReplica? TryGetLocal(string poolId) => replica;

        public PoolReplica? Find(PoolReplicaId replicaId) =>
            replica.ReplicaId == replicaId && !replica.Lost.IsCancellationRequested ? replica : null;

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) => Task.FromResult(replica);
    }

    private sealed class AnsweringCaller(RedescribeAnswer redescribe, PluginHealthReport health, TestNotifyResponse notification) : IPoolCaller
    {
        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            object answer = target switch
            {
                LifecycleTargets.Create => new CreateInstanceResponse(Everything),
                LifecycleTargets.Start => new StartInstanceResponse(health, new InstanceMenu(null, null, null, [])),
                LifecycleTargets.Health => health,
                InputTargets.Redescribe => redescribe,
                SinkTargets.TestNotify => notification,
                _ => new PoolEmpty(),
            };
            return Task.FromResult((TResponse)answer);
        }
    }
}
