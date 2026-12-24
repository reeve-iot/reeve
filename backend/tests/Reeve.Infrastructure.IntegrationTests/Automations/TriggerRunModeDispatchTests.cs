using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.IntegrationTests.Automations.Fires;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerRunModeDispatchTests : IAsyncLifetime
{
    private MachineFireRig _machine = null!;
    private ServiceProvider _services = null!;
    private AutomationFires _fires = null!;

    public async ValueTask InitializeAsync()
    {
        _machine = await MachineFireRig.StartAsync();
        _services = FiresForTests.Services(_machine.World.Cluster.ConnectionString);
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        _fires = FiresForTests.Over(scopes, _machine.RunStarts(FiresForTests.Notes(scopes)));
    }

    public async ValueTask DisposeAsync()
    {
        _fires.Dispose();
        await _services.DisposeAsync();
        await _machine.DisposeAsync();
    }

    [Fact]
    public async Task Single_skips_a_second_fire_while_the_first_run_is_still_going()
    {
        var fire = await FireOfAsync(WorkflowMode.Single);
        var hold = _machine.World.Board.HoldFirst(MachineFireRig.Node, honorsCancellation: true);

        (await _fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        (await _fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);
        hold.Release();

        var run = (await _machine.FinishedRunsAsync(_machine.World.WorkflowId)).Should()
            .ContainSingle("Single skips a fire that arrives while its run is in progress").Which;
        run.Status.Should().Be(WorkflowExecutionStatus.Succeeded, "the run in progress goes on");
        (run.AutomationId, run.TriggerId).Should().Be((fire.AutomationId, fire.TriggerId), "the stored run says what fired it");
    }

    [Fact]
    public async Task Restart_cancels_the_running_run_for_the_second_fire()
    {
        var fire = await FireOfAsync(WorkflowMode.Restart);
        var first = _machine.World.Board.HoldFirst(MachineFireRig.Node, honorsCancellation: true);

        await _fires.FireAsync(fire, CancellationToken.None);
        await first.Entered.WaitAsync(WorkflowRunWorld.Generous);

        (await _fires.FireAsync(fire, CancellationToken.None)).Should().NotBe(AutomationFireResult.NotStarted);

        IReadOnlyList<WorkflowExecutionLog> runs = [];
        await Spin.UntilAsync(
            async () => (runs = await _machine.FinishedRunsAsync(_machine.World.WorkflowId)).Count == 2,
            WorkflowRunWorld.Generous, "the second run did not start");
        runs.Select(run => run.Status).Should().BeEquivalentTo(
            [WorkflowExecutionStatus.Cancelled, WorkflowExecutionStatus.Succeeded]);
    }

    private async Task<AutomationFire> FireOfAsync(WorkflowMode mode)
    {
        await _machine.World.ConfigureWorkflowAsync(_machine.World.WorkflowId, mode, maxConcurrentRuns: 1);
        var trigger = await _machine.TriggerAsync(_machine.World.WorkflowId, BuiltInTriggerTypes.DeviceEvent, "{}");
        return new AutomationFire(
            trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow, null, null, null);
    }
}
