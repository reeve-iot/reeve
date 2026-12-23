using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitForTriggerBlockTests
{
    private static WorkflowBlockContext Context() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = Substitute.For<ILogger>(),
        Services = Substitute.For<IServiceProvider>()
    };

    [Fact]
    public async Task Execute_refuses_an_id_that_is_not_a_guid()
    {
        var inputs = new Dictionary<string, object?> { ["TriggerIds"] = "not-a-guid", ["TimeoutSeconds"] = 60L };

        var act = async () => await new WaitForTriggerBlock(TimeProvider.System).ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Execute_throws_when_TriggerIds_missing()
    {
        var block = new WaitForTriggerBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?> { ["TimeoutSeconds"] = 60L };

        var act = async () => await block.ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*TriggerIds*");
    }

    [Fact]
    public async Task Execute_throws_when_TriggerIds_empty_string()
    {
        var block = new WaitForTriggerBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?> { ["TriggerIds"] = "", ["TimeoutSeconds"] = 60L };

        var act = async () => await block.ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*TriggerIds*");
    }

    [Fact]
    public async Task Execute_throws_when_TimeoutSeconds_is_negative()
    {
        var block = new WaitForTriggerBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?> { ["TriggerIds"] = "t1", ["TimeoutSeconds"] = -5L };

        var act = async () => await block.ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*TimeoutSeconds*");
    }

    [Fact]
    public async Task Execute_refuses_a_list_of_trigger_ids()
    {
        var block = new WaitForTriggerBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?> { ["TriggerIds"] = new List<object?> { "t1", "t2", "t3" }, ["TimeoutSeconds"] = 60L };

        var act = async () => await block.ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'TriggerIds' must be a string*");
    }

    [Fact]
    public void Factory_has_Outcome_and_TriggerData_outputs()
    {
        var factory = new WaitForTriggerBlockFactory(TimeProvider.System);
        var outputNames = factory.Outputs.Select(o => o.Name).ToList();
        outputNames.Should().Contain("Outcome");
        outputNames.Should().Contain("TriggerData");
    }

    [Fact]
    public void Factory_offers_TriggerIds_and_TimeoutSeconds_as_fields_the_port_makes_required()
    {
        var factory = new WaitForTriggerBlockFactory(TimeProvider.System);
        var fields = factory.ConfigurationSchema.ToDictionary(f => f.Name, StringComparer.Ordinal);

        fields.Should().ContainKeys("TriggerIds", "TimeoutSeconds");
        fields["TriggerIds"].Required.Should().BeFalse();
        fields["TimeoutSeconds"].Required.Should().BeFalse();
        factory.Inputs.Single(p => p.Name == "TriggerIds").IsRequired.Should().BeTrue();
    }

    [Fact]
    public void Factory_IsIdempotent_is_false()
    {
        var factory = new WaitForTriggerBlockFactory(TimeProvider.System);
        factory.IsIdempotent.Should().BeFalse();
    }
}
