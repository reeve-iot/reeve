using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Blocks;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitTemplateBlockGapTests
{
    private sealed class EmptyProvider : IServiceProvider { public object? GetService(Type t) => null; }

    private static WorkflowBlockContext Ctx() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new EmptyProvider(),
    };

    private static Func<Task> Run(Dictionary<string, object?> inputs) =>
        () => new WaitTemplateBlock(TimeProvider.System).ExecuteOrWaitAsync(inputs, Ctx(), CancellationToken.None);

    [Fact]
    public async Task Null_timeout_reports_required_not_nre()
    {
        await Run(new Dictionary<string, object?> { ["Expression"] = "expr:true", ["TimeoutSeconds"] = null })
            .Should().ThrowAsync<ArgumentException>().WithMessage("*'TimeoutSeconds' is required*");
    }

    [Fact]
    public async Task A_poll_override_that_is_not_a_long_is_refused()
    {
        await Run(new Dictionary<string, object?> { ["TimeoutSeconds"] = 60L, ["PollIntervalSecondsOverride"] = 10 })
            .Should().ThrowAsync<ArgumentException>().WithMessage("'PollIntervalSecondsOverride' must be an Int, not *.");
    }
}
