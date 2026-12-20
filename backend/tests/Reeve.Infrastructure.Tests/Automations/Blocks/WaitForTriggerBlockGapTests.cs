using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Blocks;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitForTriggerBlockGapTests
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
        () => new WaitForTriggerBlock(TimeProvider.System).ExecuteAsync(inputs, Ctx(), CancellationToken.None);

    [Fact]
    public async Task Missing_triggerIds_requires_at_least_one()
    {
        await Run(new Dictionary<string, object?> { ["TimeoutSeconds"] = 300L })
            .Should().ThrowAsync<ArgumentException>().WithMessage("*at least one trigger id*");
    }

    [Fact]
    public async Task Null_triggerIds_requires_at_least_one_not_type_error()
    {
        await Run(new Dictionary<string, object?> { ["TriggerIds"] = null, ["TimeoutSeconds"] = 300L })
            .Should().ThrowAsync<ArgumentException>().WithMessage("*at least one trigger id*");
    }

    [Fact]
    public async Task Missing_timeout_is_required()
    {
        await Run(new Dictionary<string, object?> { ["TriggerIds"] = "t1" })
            .Should().ThrowAsync<ArgumentException>().WithMessage("*'TimeoutSeconds' is required*");
    }

    [Fact]
    public async Task Null_timeout_is_required_not_type_error()
    {
        await Run(new Dictionary<string, object?> { ["TriggerIds"] = "t1", ["TimeoutSeconds"] = null })
            .Should().ThrowAsync<ArgumentException>().WithMessage("*'TimeoutSeconds' is required*");
    }

    [Fact]
    public void SuspendException_rejects_null_result()
    {
        var act = () => new WorkflowSuspendException(null!);
        act.Should().Throw<ArgumentNullException>();
    }
}
