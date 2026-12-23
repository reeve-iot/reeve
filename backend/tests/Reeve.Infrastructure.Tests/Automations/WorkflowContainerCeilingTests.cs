using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowContainerCeilingTests
{
    private static Task<MachineDriveResult> RunLoopThatSleepsAsync(int? ceilingSeconds)
    {
        var graph = MachineGraphs.Chain(MachineGraphs.ForLoop("loop", 3, MachineGraphs.Body(
            new GraphStep("sleep", "WaitForDuration") { Config = new Dictionary<string, object?> { ["DurationMs"] = 4000 } })));
        var world = ReeveMachineWorlds.Build(
            graph, new ReeveMachineEffects(), new ReeveMachineWorldOptions { ContainerTimeoutSeconds = ceilingSeconds });
        return new MachineReferenceDriver(world).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_loop_whose_body_waits_past_the_ceiling_ends_as_a_timeout_that_names_it()
    {
        var run = await RunLoopThatSleepsAsync(ceilingSeconds: 5);

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure;
        failure.NodeId.Should().Be("loop");
        failure.Message.Should().Contain("timeout of '00:00:05'");
    }

    [Fact]
    public async Task A_loop_without_a_ceiling_goes_on_until_its_body_is_done()
    {
        var run = await RunLoopThatSleepsAsync(ceilingSeconds: null);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(86_401)]
    public void A_ceiling_outside_the_range_is_refused_by_the_option_itself(int seconds)
    {
        var build = () => new WorkflowEngineOptions
        {
            ContainerTimeoutSeconds = seconds
        };

        build.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("*Workflow:Engine:ContainerTimeoutSeconds*");
    }
}
