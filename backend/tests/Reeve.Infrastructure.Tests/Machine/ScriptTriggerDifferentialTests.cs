#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class ScriptTriggerDifferentialTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid Target = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(ScriptStartAnswerKind.Returns)]
    [InlineData(ScriptStartAnswerKind.Refuses)]
    [InlineData(ScriptStartAnswerKind.Parks)]
    public async Task A_script_trigger_starts_the_workflow_once_and_answers_the_same_on_both_sides(ScriptStartAnswerKind answer)
    {
        var graph = MachineGraphs.Chain(new GraphStep("probe", ScriptTriggerProbeBlock.TypeId));
        MachineWorld Build(ReeveMachineEffects effects)
        {
            effects.Starter.Answer = answer;
            effects.Starter.Outputs = new Dictionary<string, object?> { ["total"] = 3 };
            return ReeveMachineWorlds.Build(
                graph, effects, new ReeveMachineWorldOptions { Mode = MachineLeafMode.Awaited, ExtraBlocks = [new ScriptTriggerProbeBlock(Target)] });
        }

        var run = await ReeveMachineChecks.DifferentialAsync($"script trigger {answer}", Build);
        var cut = await MachineHarness.CutAnywhereAsync(new MachineScenario($"script trigger {answer}", () => Build(new ReeveMachineEffects())));

        var reference = await new MachineReferenceDriver(Build(new ReeveMachineEffects())).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var response = ReeveMachineChecks.OutputOf(reference, "probe", "Response").GetString()!;

        ReeveMachineChecks.AssertWalk(run.Report);
        switch (answer)
        {
            case ScriptStartAnswerKind.Returns:
                response.Should().Contain("\"total\":3").And.NotContain("12121212");
                break;
            case ScriptStartAnswerKind.Refuses:
                response.Should().Contain("the starter refused the run").And.NotContain("\"total\"");
                break;
            default:
                response.Should().Contain("12121212-1212-1212-1212-121212121212").And.NotContain("\"total\"");
                break;
        }

        cut.Cuts.Should().BeGreaterThan(0);
        foreach (var side in new[] { run.Machine, run.OneX })
        {
            var start = side.Starter.Starts.Should().ContainSingle().Subject;
            start.WorkflowId.Should().Be(Target);
            start.ParentExecutionId.Should().Be(ReeveMachineWorlds.ExecutionId);
            start.Chain.Should().Equal(Target);
        }
    }
}
