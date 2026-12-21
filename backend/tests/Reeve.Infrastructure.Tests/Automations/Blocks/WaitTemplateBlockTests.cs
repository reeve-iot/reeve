using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Automations;
using ReeveWorkflow.Core.Expressions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitTemplateBlockTests
{
    private static WorkflowBlockContext Context() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = Substitute.For<ILogger>(),
        Services = Substitute.For<IServiceProvider>()
    };

    [Fact]
    public async Task Execute_throws_when_PollIntervalSecondsOverride_is_less_than_5()
    {
        var block = new WaitTemplateBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?>
        {
            ["Expression"] = "expr:1 == 1",
            ["TimeoutSeconds"] = 60L,
            ["PollIntervalSecondsOverride"] = 4L
        };

        var act = async () => await block.ExecuteAsync(inputs, Context(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*PollIntervalSecondsOverride*");
    }

    [Fact]
    public async Task Execute_throws_WorkflowSuspendException_with_WaitTemplate_kind()
    {
        var block = new WaitTemplateBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?> { ["Expression"] = "expr:1 == 1", ["TimeoutSeconds"] = 60L };

        var ex = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => block.ExecuteAsync(inputs, Context(), CancellationToken.None));

        ex.SuspendResult.Kind.Should().Be(WorkflowSuspensionKind.WaitTemplate);
    }

    [Fact]
    public async Task Execute_parks_a_config_naming_the_Expression_input()
    {
        var block = new WaitTemplateBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?> { ["TimeoutSeconds"] = 60L };

        var ex = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => block.ExecuteAsync(inputs, Context(), CancellationToken.None));

        var config = JsonSerializer.Deserialize<WorkflowWaitTemplateConfig>(ex.SuspendResult.ConfigJson);

        config.Should().NotBeNull();
        config!.Input.Should().Be("Expression", "the waker evaluates the compiled tree of the input the config names");
        config.PollIntervalSecondsOverride.Should().BeNull();
    }

    [Fact]
    public async Task Execute_ConfigJson_includes_PollIntervalSecondsOverride_when_provided()
    {
        var block = new WaitTemplateBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?>
        {
            ["Expression"] = "expr:1 == 1",
            ["TimeoutSeconds"] = 60L,
            ["PollIntervalSecondsOverride"] = 10L
        };

        var ex = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => block.ExecuteAsync(inputs, Context(), CancellationToken.None));

        var config = JsonSerializer.Deserialize<WorkflowWaitTemplateConfig>(ex.SuspendResult.ConfigJson);

        config!.PollIntervalSecondsOverride.Should().Be(10);
    }

    [Fact]
    public async Task Execute_TimeoutAtUtc_approximately_correct()
    {
        var before = DateTimeOffset.UtcNow;
        var block = new WaitTemplateBlock(TimeProvider.System);
        var inputs = new Dictionary<string, object?> { ["Expression"] = "expr:1 == 1", ["TimeoutSeconds"] = 300L };

        var ex = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => block.ExecuteAsync(inputs, Context(), CancellationToken.None));

        var after = DateTimeOffset.UtcNow;
        ex.SuspendResult.TimeoutAtUtc.Should().BeOnOrAfter(before.AddSeconds(299));
        ex.SuspendResult.TimeoutAtUtc.Should().BeOnOrBefore(after.AddSeconds(301));
    }

    [Fact]
    public void DependencyWalker_classifies_helper_only_expression_as_helper_deps()
    {
        var walker = ExpressionDependencyWalker.Instance;
        var deps = walker.DependenciesFromSource("expr:${helper.vacation_mode} == true");

        deps.Should().NotBeEmpty();
        deps.Should().NotBeEmpty().And.AllSatisfy(d => d.Should().StartWith("helper:"));
    }

    [Fact]
    public void DependencyWalker_classifies_non_helper_expression_as_non_helper_deps()
    {
        var walker = ExpressionDependencyWalker.Instance;
        var deps = walker.DependenciesFromSource("expr:${device.kitchen.temperature} > 22");

        deps.Should().NotBeEmpty();
        deps.Should().NotBeEmpty().And.AllSatisfy(d => d.Should().NotStartWith("helper:"));
    }

    [Fact]
    public void DependencyWalker_classifies_mixed_expression_as_both_helper_and_non_helper()
    {
        var walker = ExpressionDependencyWalker.Instance;
        var deps = walker.DependenciesFromSource("expr:${helper.vacation_mode} && ${device.kitchen.temperature} > 22");

        var helperDeps = deps.Where(d => d.StartsWith("helper:", StringComparison.Ordinal)).ToList();
        var nonHelperDeps = deps.Where(d => !d.StartsWith("helper:", StringComparison.Ordinal)).ToList();

        helperDeps.Should().NotBeEmpty("mixed expression has helper refs");
        nonHelperDeps.Should().NotBeEmpty("mixed expression has non-helper refs");
    }

    [Fact]
    public void DependencyWalker_returns_empty_for_blank_expression()
    {
        var walker = ExpressionDependencyWalker.Instance;
        var deps = walker.DependenciesFromSource(null);
        deps.Should().BeEmpty();

        var deps2 = walker.DependenciesFromSource("");
        deps2.Should().BeEmpty();
    }

    [Fact]
    public void Factory_has_correct_BlockTypeId()
    {
        var factory = new WaitTemplateBlockFactory(TimeProvider.System);
        factory.BlockTypeId.Should().Be("WaitTemplate");
    }

    [Fact]
    public void Factory_has_Outcome_and_LastEvaluation_outputs()
    {
        var factory = new WaitTemplateBlockFactory(TimeProvider.System);
        var outputNames = factory.Outputs.Select(o => o.Name).ToList();
        outputNames.Should().Contain("Outcome");
        outputNames.Should().Contain("LastEvaluation");
    }

    [Fact]
    public void Factory_offers_Expression_and_TimeoutSeconds_as_fields_the_port_makes_required()
    {
        var factory = new WaitTemplateBlockFactory(TimeProvider.System);
        var fields = factory.ConfigurationSchema.ToDictionary(f => f.Name, StringComparer.Ordinal);

        fields.Should().ContainKeys("Expression", "TimeoutSeconds", "PollIntervalSecondsOverride");
        fields["Expression"].Required.Should().BeFalse();
        fields["TimeoutSeconds"].Required.Should().BeFalse();
        fields["PollIntervalSecondsOverride"].Required.Should().BeFalse();
        factory.Inputs.Single(p => p.Name == "Expression").IsRequired.Should().BeTrue();
    }

    [Fact]
    public void Factory_IsIdempotent_is_false()
    {
        var factory = new WaitTemplateBlockFactory(TimeProvider.System);
        factory.IsIdempotent.Should().BeFalse();
    }
}
