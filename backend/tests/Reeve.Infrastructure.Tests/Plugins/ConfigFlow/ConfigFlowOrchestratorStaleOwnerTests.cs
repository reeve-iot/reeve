using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    [Fact]
    public async Task A_step_whose_flow_a_peer_adopted_meanwhile_writes_nothing_and_says_the_owner_is_lost()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var stale = new ReplicaProcess("stale", Guid.NewGuid());
        var peer = new ReplicaProcess("peer", Guid.NewGuid());
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), replicaRelay: RelayAt(stale));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        store.BeforeUpdate = id => store.ChangeOwnerAsync(id, stale, peer, CancellationToken.None).GetAwaiter().GetResult();

        var submit = () => orchestrator.SubmitAsync(
            TestUserId, flowId, "step1", new Dictionary<string, object?> { ["name"] = "kitchen" }, CancellationToken.None);

        await submit.Should().ThrowAsync<FlowOwnerLostException>();
        var stored = await store.GetAsync(flowId, CancellationToken.None);
        stored!.Owner.Should().Be(peer);
        stored.CurrentStepId.Should().Be("step1", "the adopter continues from the step it took over");
        stored.StepAnswers.Should().BeEmpty("the former owner's answers are not written");
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("poll")]
    public async Task A_retry_or_poll_whose_flow_a_peer_adopted_meanwhile_writes_nothing_and_says_the_owner_is_lost(string outcome)
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ScriptedFactory((_, _) => Task.FromResult<ConfigFlowResult>(
            outcome == "retry" ? new ConfigFlowResult.Retry("again") : new ConfigFlowResult.Poll("step1", 1000)));
        var stale = new ReplicaProcess("stale", Guid.NewGuid());
        var peer = new ReplicaProcess("peer", Guid.NewGuid());
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), replicaRelay: RelayAt(stale));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        store.BeforeUpdate = id => store.ChangeOwnerAsync(id, stale, peer, CancellationToken.None).GetAwaiter().GetResult();

        var submit = () => orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        await submit.Should().ThrowAsync<FlowOwnerLostException>();
        (await store.GetAsync(flowId, CancellationToken.None))!.Owner.Should().Be(peer);
    }

    [Fact]
    public async Task A_step_of_a_flow_still_owned_here_is_written()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.SubmitAsync(
            TestUserId, flowId, "step1", new Dictionary<string, object?> { ["name"] = "kitchen" }, CancellationToken.None);

        (await store.GetAsync(flowId, CancellationToken.None))!.CurrentStepId.Should().Be("step2");
    }
}
