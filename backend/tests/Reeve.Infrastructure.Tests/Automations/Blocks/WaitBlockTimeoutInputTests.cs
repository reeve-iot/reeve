using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitBlockTimeoutInputTests
{
    private const string Template = "WaitTemplate";
    private const string Trigger = "WaitForTrigger";

    private sealed class EmptyProvider : IServiceProvider { public object? GetService(Type t) => null; }

    private static WorkflowBlockContext Ctx() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new EmptyProvider(),
    };

    private static Func<Task> Run(string block, Dictionary<string, object?> inputs)
    {
        IWorkflowLeafWaits plugin = block == Template ? new WaitTemplateBlock(TimeProvider.System) : new WaitForTriggerBlock(TimeProvider.System);
        if (block == Trigger)
        {
            inputs["TriggerIds"] = "t1";
        }

        return () => plugin.ExecuteOrWaitAsync(inputs, Ctx(), CancellationToken.None);
    }

    [Theory]
    [InlineData(Template)]
    [InlineData(Trigger)]
    public async Task A_missing_timeout_is_refused(string block)
    {
        await Run(block, new Dictionary<string, object?> { ["Expression"] = "expr:1 == 1" })
            .Should().ThrowAsync<ArgumentException>().WithMessage("*TimeoutSeconds*");
    }

    [Theory]
    [InlineData(Template)]
    [InlineData(Trigger)]
    public async Task A_zero_timeout_is_refused(string block)
    {
        await Run(block, new Dictionary<string, object?> { ["Expression"] = "expr:1 == 1", ["TimeoutSeconds"] = 0L })
            .Should().ThrowAsync<ArgumentException>().WithMessage("*TimeoutSeconds*");
    }

    [Theory]
    [InlineData(Template)]
    [InlineData(Trigger)]
    public async Task A_timeout_above_ints_range_is_refused_by_the_block_not_overflowed(string block)
    {
        await Run(block, new Dictionary<string, object?> { ["TimeoutSeconds"] = 3_000_000_000L })
            .Should().ThrowAsync<ArgumentException>().WithMessage("'TimeoutSeconds' must be at most 2147483647.");
    }

    [Theory]
    [InlineData(Template, long.MinValue)]
    [InlineData(Trigger, long.MinValue)]
    [InlineData(Trigger, -4294967295L)]
    public async Task A_timeout_far_below_ints_range_is_refused_by_the_minimum(string block, long value)
    {
        await Run(block, new Dictionary<string, object?> { ["TimeoutSeconds"] = value })
            .Should().ThrowAsync<ArgumentException>().WithMessage("'TimeoutSeconds' must be > 0.");
    }

    [Theory]
    [InlineData(Template, 60)]
    [InlineData(Template, 60.0)]
    [InlineData(Template, "60")]
    [InlineData(Trigger, 60)]
    [InlineData(Trigger, 60.0)]
    [InlineData(Trigger, "60")]
    public async Task A_timeout_that_is_not_a_long_is_refused(string block, object value)
    {
        await Run(block, new Dictionary<string, object?> { ["TimeoutSeconds"] = value })
            .Should().ThrowAsync<ArgumentException>().WithMessage("'TimeoutSeconds' must be an Int, not *.");
    }
}
