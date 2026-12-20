#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;
using static Reeve.Infrastructure.Tests.Automations.Blocks.PropertyBlockTestSupport;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitForPropertyLeafAnswerTests
{
    private readonly Guid deviceId = Guid.NewGuid();
    private readonly IWorkflowBlockExpressions expressions = Substitute.For<IWorkflowBlockExpressions>();
    private readonly FakeTimeProvider time = new(Now);

    private LightDevice Light(bool isOn) =>
        new(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: isOn);

    private Dictionary<string, object?> Inputs(long? timeoutSeconds = null)
    {
        var inputs = new Dictionary<string, object?>(Target(deviceId, "light.isOn"));
        if (timeoutSeconds is not null)
            inputs["TimeoutSeconds"] = timeoutSeconds;
        return inputs;
    }

    private void PredicateAnswers(bool answer) =>
        expressions.Evaluate("Predicate", Arg.Any<IReadOnlyDictionary<string, object?>>()).Returns(answer);

    private async Task<WorkflowLeafAnswer> AnswerAsync(bool stateIsOn, bool holds, long? timeoutSeconds = null)
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(stateIsOn));
        PredicateAnswers(holds);
        return await new WaitForPropertyBlock(time).ExecuteOrWaitAsync(
            Inputs(timeoutSeconds), Context(db, expressions: expressions), CancellationToken.None);
    }

    [Fact]
    public async Task A_state_that_already_satisfies_the_predicate_answers_done_with_the_outputs_the_one_x_path_returns()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: true));
        PredicateAnswers(true);
        var context = Context(db, expressions: expressions);
        var block = new WaitForPropertyBlock(time);

        var answer = await block.ExecuteOrWaitAsync(Inputs(), context, CancellationToken.None);
        var oneX = await block.ExecuteAsync(Inputs(), context, CancellationToken.None);

        answer.Should().BeOfType<WorkflowLeafAnswer.DoneAnswer>().Which.Outputs.Should().BeEquivalentTo(oneX);
        oneX["Outcome"].Should().Be("satisfied");
    }

    [Fact]
    public async Task A_state_that_does_not_satisfy_answers_a_trigger_wait_on_the_device_and_the_property_key()
    {
        var answer = await AnswerAsync(stateIsOn: false, holds: false);

        var wait = answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request
            .Should().BeOfType<WorkflowWaitTrigger>().Subject;
        var device = deviceId.ToString("D");
        wait.Keys.Should().Equal(device, $"{device}/light.isOn");
        wait.Check.Should().Be(new WorkflowWaitCheck("Predicate"));
    }

    [Fact]
    public async Task The_wait_carries_the_property_target_as_host_data()
    {
        var answer = await AnswerAsync(stateIsOn: false, holds: false);

        var wait = answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request;
        var id = deviceId.ToString("D");
        System.Text.Json.JsonDocument.Parse(wait.HostJson!).RootElement.EnumerateObject()
            .Select(member => (member.Name, member.Value.GetString())).Should().Equal(("deviceId", id), ("key", "light.isOn"));
    }

    [Theory]
    [InlineData(null, 300)]
    [InlineData(45L, 45)]
    public async Task The_wait_times_out_after_the_timeout_seconds_or_the_default(long? given, int expectedSeconds)
    {
        var answer = await AnswerAsync(stateIsOn: false, holds: false, given);

        answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request
            .Should().BeOfType<WorkflowWaitTrigger>().Which.Timeout.Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public async Task Both_paths_agree_on_the_instant_the_wait_times_out()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: false));
        PredicateAnswers(false);
        var context = Context(db, expressions: expressions);
        var block = new WaitForPropertyBlock(time);

        var answer = await block.ExecuteOrWaitAsync(Inputs(60), context, CancellationToken.None);
        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => block.ExecuteAsync(Inputs(60), context, CancellationToken.None));

        var wait = answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request.Should().BeOfType<WorkflowWaitTrigger>().Subject;
        (parked.SuspendResult.TimeoutAtUtc - time.GetUtcNow()).Should().Be(wait.Timeout!.Value);
    }

    [Fact]
    public async Task A_device_the_owner_may_not_view_is_refused_on_the_machine_path_without_a_wait()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: false));
        var context = Context(db, expressions: expressions, hiddenFromOwner: [deviceId]);

        var act = () => new WaitForPropertyBlock(time).ExecuteOrWaitAsync(Inputs(), context, CancellationToken.None);

        await act.Should().ThrowAsync<DeviceTargetException>();
    }
}
