using AwesomeAssertions;
using ReeveWorkflow.Core.Expressions;
using Reeve.Infrastructure.Automations.Blocks;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitTemplateBlockTests
{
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
        var factory = new WaitTemplateBlockFactory();
        factory.BlockTypeId.Should().Be("WaitTemplate");
    }

    [Fact]
    public void Factory_has_Outcome_and_LastEvaluation_outputs()
    {
        var factory = new WaitTemplateBlockFactory();
        var outputNames = factory.Outputs.Select(o => o.Name).ToList();
        outputNames.Should().Contain("Outcome");
        outputNames.Should().Contain("LastEvaluation");
    }

    [Fact]
    public void Factory_offers_Expression_and_TimeoutSeconds_as_fields_the_port_makes_required()
    {
        var factory = new WaitTemplateBlockFactory();
        var fields = factory.ConfigurationSchema.ToDictionary(f => f.Name, StringComparer.Ordinal);

        fields.Keys.Should().BeEquivalentTo("Expression", "TimeoutSeconds");
        fields["Expression"].Required.Should().BeFalse();
        fields["TimeoutSeconds"].Required.Should().BeFalse();
        factory.Inputs.Single(p => p.Name == "Expression").IsRequired.Should().BeTrue();
    }

    [Fact]
    public void Factory_IsIdempotent_is_false()
    {
        var factory = new WaitTemplateBlockFactory();
        factory.IsIdempotent.Should().BeFalse();
    }
}
