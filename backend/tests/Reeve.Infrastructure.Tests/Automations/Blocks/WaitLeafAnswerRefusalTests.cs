#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;
using static Reeve.Infrastructure.Tests.Automations.Blocks.PropertyBlockTestSupport;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitLeafAnswerRefusalTests
{
    private sealed class EmptyProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class CountingClock : FakeTimeProvider
    {
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return base.GetUtcNow();
        }
    }

    private static WorkflowBlockContext Context() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new EmptyProvider(),
    };

    private static async Task<string> RefusalOf(Func<Task> act) => (await act.Should().ThrowAsync<ArgumentException>()).Which.Message;

    public static TheoryData<string, object?, string> TriggerRefusals => new()
    {
        { "", 60L, "WaitForTriggerBlock requires at least one trigger id in 'TriggerIds'." },
        { "not-a-guid", 60L, "Trigger 'not-a-guid' is not a trigger of this workflow owner's automations." },
        { "not-a-guid", 0L, "'TimeoutSeconds' must be > 0." },
    };

    [Theory]
    [MemberData(nameof(TriggerRefusals))]
    public async Task A_trigger_wait_answered_as_a_leaf_is_refused_with_the_text_of_the_parking_entry_point_and_never_reads_the_clock(
        string triggerIds, object? timeout, string expected)
    {
        var clock = new CountingClock();
        var block = new WaitForTriggerBlock(clock);
        var inputs = new Dictionary<string, object?> { ["TriggerIds"] = triggerIds, ["TimeoutSeconds"] = timeout };

        var asLeaf = await RefusalOf(() => block.ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None));
        var parking = await RefusalOf(() => block.ExecuteAsync(inputs, Context(), CancellationToken.None));

        asLeaf.Should().Be(expected).And.Be(parking);
        clock.Reads.Should().Be(0);
    }

    [Fact]
    public void The_trigger_factory_creates_a_block_that_answers_waits_as_a_leaf()
    {
        var block = new WaitForTriggerBlockFactory(TimeProvider.System).Create();

        block.Should().BeOfType<WaitForTriggerBlock>().Which.Should().BeAssignableTo<IWorkflowLeafWaits>();
    }

    [Fact]
    public async Task A_property_wait_answered_as_a_leaf_is_refused_for_a_zero_timeout_with_the_text_of_the_parking_entry_point()
    {
        var inputs = new Dictionary<string, object?>(Target(Guid.NewGuid(), "light.brightness")) { ["TimeoutSeconds"] = 0L };
        var block = new WaitForPropertyBlock(TimeProvider.System);

        var asLeaf = await RefusalOf(() => block.ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None));
        var parking = await RefusalOf(() => block.ExecuteAsync(inputs, Context(), CancellationToken.None));

        asLeaf.Should().Be("'TimeoutSeconds' must be > 0.").And.Be(parking);
    }
}
