using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    private static readonly ReplicaProcess OwnerProcess = new("owner", Guid.NewGuid());
    private static readonly ReplicaProcess AborterProcess = new("aborter", Guid.NewGuid());

    private sealed class TwoReplicas
    {
        private readonly int endHookTimeoutMs;

        public TwoReplicas(int endHookTimeoutMs = 5_000)
        {
            this.endHookTimeoutMs = endHookTimeoutMs;
            OwnerAnswer = DeliverToOwnerAsync;
        }

        public FakeTimeProvider Time { get; } = new();
        public EndHookActionPlugin OwnerPlugin { get; } = new();
        public EndHookActionPlugin AborterPlugin { get; } = new();
        public List<CancellationToken> SendTokens { get; } = [];
        public InMemoryConfigFlowStore Store { get; } = new();
        public FlowEndClaims Claims { get; } = new();
        public ConfigFlowOrchestrator Owner { get; private set; } = null!;
        public ConfigFlowOrchestrator Aborter { get; private set; } = null!;
        public IReplicaRequestRelay AborterRelay { get; } = Substitute.For<IReplicaRequestRelay>();
        public List<string> Sent { get; } = [];
        public string FlowId { get; private set; } = null!;

        public Func<string, Task<ReplicaRelayOutcome>> OwnerAnswer { get; set; }

        public async Task<string> StartAsync()
        {
            var factory = new ActionFlowFactory();
            var instanceId = Guid.NewGuid();
            Owner = BuildOrchestrator(Store, BuildRegistry(factory), pluginInstanceManager: ManagerFor(OwnerPlugin, instanceId, factory),
                replicaRelay: RelayAt(OwnerProcess), redis: Claims.Multiplexer, endHookTimeoutMs: endHookTimeoutMs, time: Time);
            AborterRelay.Local.Returns(AborterProcess);
            AborterRelay.SendAsync(Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Sent.Add(call.ArgAt<string>(1));
                    SendTokens.Add(call.ArgAt<CancellationToken>(4));
                    return OwnerAnswer(call.ArgAt<string>(2));
                });
            Aborter = BuildOrchestrator(Store, BuildRegistry(factory), pluginInstanceManager: ManagerFor(AborterPlugin, instanceId, factory),
                replicaRelay: AborterRelay, redis: Claims.Multiplexer, endHookTimeoutMs: endHookTimeoutMs, time: Time);
            (FlowId, _) = await Owner.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
            return FlowId;
        }

        public async Task<ReplicaRelayOutcome> DeliverToOwnerAsync(string payload)
        {
            var (target, reason) = ConfigFlowEndRelay.Read(payload);
            await RunnerOf(Owner).RunHereAsync(target, reason, CancellationToken.None);
            return new ReplicaRelayOutcome.Answered(ConfigFlowEndRelay.Done);
        }

        private static Reeve.Infrastructure.Plugins.IPluginInstanceManager ManagerFor(
            EndHookActionPlugin plugin, Guid instanceId, ActionFlowFactory factory)
        {
            var manager = Substitute.For<Reeve.Infrastructure.Plugins.IPluginInstanceManager>();
            manager.GetPlugin(instanceId).Returns(plugin);
            manager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
            return manager;
        }
    }

    [Fact]
    public async Task An_abort_on_a_replica_that_does_not_own_the_flow_tells_the_owners_plugin_once()
    {
        var replicas = new TwoReplicas();
        await replicas.StartAsync();

        await replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None);

        await Settled(replicas.Owner);
        await Settled(replicas.Aborter);
        replicas.OwnerPlugin.Ends.Should().Equal(new EndCall(replicas.FlowId, ConfigFlowEndReason.Aborted));
        replicas.AborterPlugin.Ends.Should().BeEmpty("the plugin's work is on the owner, not here");
        replicas.Sent.Should().Equal(ConfigFlowEndRelay.Kind);
        replicas.Store.HasFlow(replicas.FlowId).Should().BeFalse();
    }

    [Fact]
    public async Task An_abort_whose_owner_is_fenced_and_answers_busy_tells_the_plugin_here_once()
    {
        var replicas = new TwoReplicas();
        await replicas.StartAsync();
        replicas.OwnerAnswer = _ => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered(ConfigFlowEndRelay.Busy));

        await replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None);

        await Settled(replicas.Owner);
        await Settled(replicas.Aborter);
        replicas.AborterPlugin.Ends.Should().Equal(new EndCall(replicas.FlowId, ConfigFlowEndReason.Aborted));
        replicas.OwnerPlugin.Ends.Should().BeEmpty("a fenced owner ran nothing");
    }

    public enum OwnerOutcome { TargetGone, NotTaken, NoAnswer, Failed, SendThrows }

    [Theory]
    [InlineData(OwnerOutcome.TargetGone, true)]
    [InlineData(OwnerOutcome.TargetGone, false)]
    [InlineData(OwnerOutcome.NotTaken, false)]
    [InlineData(OwnerOutcome.NoAnswer, true)]
    [InlineData(OwnerOutcome.NoAnswer, false)]
    [InlineData(OwnerOutcome.Failed, true)]
    [InlineData(OwnerOutcome.Failed, false)]
    [InlineData(OwnerOutcome.SendThrows, false)]
    public async Task An_abort_whose_owner_does_not_answer_cleanly_tells_the_plugin_exactly_once(OwnerOutcome outcome, bool ownerRanTheHook)
    {
        var replicas = new TwoReplicas();
        await replicas.StartAsync();
        replicas.OwnerAnswer = async payload =>
        {
            if (ownerRanTheHook) await replicas.DeliverToOwnerAsync(payload);
            return outcome switch
            {
                OwnerOutcome.TargetGone => new ReplicaRelayOutcome.TargetGone(),
                OwnerOutcome.NotTaken => new ReplicaRelayOutcome.NotTaken(),
                OwnerOutcome.NoAnswer => new ReplicaRelayOutcome.NoAnswer(),
                OwnerOutcome.Failed => new ReplicaRelayOutcome.Failed(),
                _ => throw new InvalidOperationException("redis down"),
            };
        };

        await replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None);

        await Settled(replicas.Owner);
        await Settled(replicas.Aborter);
        (replicas.OwnerPlugin.Ends.Count + replicas.AborterPlugin.Ends.Count).Should().Be(1);
        (replicas.OwnerPlugin.Ends.Count == 1).Should().Be(ownerRanTheHook, "the replica that ran the hook first is the only one");
    }

    [Fact]
    public async Task An_abort_returns_at_once_and_a_relay_that_never_answers_is_given_its_whole_window_before_the_local_hook()
    {
        var replicas = new TwoReplicas(endHookTimeoutMs: 200);
        await replicas.StartAsync();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<ReplicaRelayOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        replicas.OwnerAnswer = _ =>
        {
            sent.TrySetResult();
            return answer.Task;
        };

        await replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None).WaitAsync(Patience);

        replicas.Store.HasFlow(replicas.FlowId).Should().BeFalse();
        await sent.Task.WaitAsync(Patience);
        var sendToken = replicas.SendTokens.Should().ContainSingle().Subject;
        sendToken.Register(() => answer.TrySetCanceled(sendToken));
        replicas.Time.Advance(TimeSpan.FromMilliseconds(200));
        sendToken.IsCancellationRequested.Should().BeFalse("the owner may take the relay's pick-up window, not only the hook bound");
        replicas.AborterPlugin.Ends.Should().BeEmpty("the owner has not been given up on");

        replicas.Time.Advance(RelaySendOverhead);
        await Settled(replicas.Aborter);

        sendToken.IsCancellationRequested.Should().BeTrue("the relay is told to stop once its window is over");
        replicas.AborterPlugin.Ends.Should().Equal(new EndCall(replicas.FlowId, ConfigFlowEndReason.Aborted));
        replicas.OwnerPlugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_relay_that_answers_not_taken_only_after_the_abort_returned_still_gets_the_local_hook_once()
    {
        var replicas = new TwoReplicas();
        await replicas.StartAsync();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replicas.OwnerAnswer = async _ =>
        {
            sent.TrySetResult();
            await release.Task;
            return new ReplicaRelayOutcome.NotTaken();
        };

        await replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None).WaitAsync(Patience);
        await sent.Task.WaitAsync(Patience);

        replicas.Store.HasFlow(replicas.FlowId).Should().BeFalse("the abort answered while the relay was still waiting");
        replicas.AborterPlugin.Ends.Should().BeEmpty();
        release.SetResult();
        await Settled(replicas.Aborter);
        replicas.AborterPlugin.Ends.Should().Equal(new EndCall(replicas.FlowId, ConfigFlowEndReason.Aborted));
        replicas.OwnerPlugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task An_abort_whose_owner_is_not_taken_and_whose_local_hook_hangs_still_returns_and_cancels_the_hook_at_its_bound()
    {
        var replicas = new TwoReplicas(endHookTimeoutMs: 200);
        await replicas.StartAsync();
        replicas.OwnerAnswer = _ => Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.NotTaken());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hung = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        replicas.AborterPlugin.OnEnded = async ct =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { hung.TrySetResult(true); throw; }
        };

        await replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None).WaitAsync(Patience);
        await entered.Task.WaitAsync(Patience);
        replicas.Time.Advance(TimeSpan.FromMilliseconds(200));

        (await hung.Task.WaitAsync(Patience)).Should().BeTrue("the hook's token is cancelled at the hook bound, with the whole bound spent on the hook");
    }

    [Fact]
    public async Task Aborts_of_one_flow_on_both_replicas_at_once_tell_the_plugin_once_in_total()
    {
        var replicas = new TwoReplicas();
        await replicas.StartAsync();

        var results = await Task.WhenAll(
            Settle(replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None)),
            Settle(replicas.Owner.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None)));

        results.Should().Contain(r => r == null, "one abort wins");
        await Settled(replicas.Owner);
        await Settled(replicas.Aborter);
        (replicas.OwnerPlugin.Ends.Count + replicas.AborterPlugin.Ends.Count).Should().Be(1);
        replicas.OwnerPlugin.Ends.Should().NotBeEmpty().And.OnlyContain(e => e.Reason == ConfigFlowEndReason.Aborted);
    }

    [Fact]
    public async Task An_abort_that_lost_the_claim_sends_nothing_to_the_owner()
    {
        var replicas = new TwoReplicas();
        await replicas.StartAsync();
        replicas.Claims.Keys.Add(ConfigFlowOrchestrator.TombstoneKey(replicas.FlowId));

        var abort = () => replicas.Aborter.AbortAsync(TestUserId, replicas.FlowId, CancellationToken.None);

        await abort.Should().ThrowAsync<ConfigFlowNotFoundException>();

        replicas.Sent.Should().BeEmpty();
        await Settled(replicas.Owner);
        await Settled(replicas.Aborter);
        replicas.OwnerPlugin.Ends.Should().BeEmpty();
        replicas.AborterPlugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task The_owner_runs_the_end_hook_without_claiming_the_end_again()
    {
        var replicas = new TwoReplicas();
        await replicas.StartAsync();
        var target = ConfigFlowEndTarget.From(replicas.Store.Peek(replicas.FlowId));
        replicas.Claims.Keys.Add(ConfigFlowOrchestrator.TombstoneKey(replicas.FlowId));

        await RunnerOf(replicas.Owner).RunHereAsync(target, ConfigFlowEndReason.Aborted, CancellationToken.None);

        await Settled(replicas.Owner);
        await Settled(replicas.Aborter);
        replicas.OwnerPlugin.Ends.Should().Equal(new EndCall(replicas.FlowId, ConfigFlowEndReason.Aborted));
    }

    private static async Task<Exception?> Settle(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
