using AwesomeAssertions;
using Reeve.Application.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintNumberStepTests
{
    [Fact]
    public void Negative_Value_Aligned_FromNegativeMin_ReturnsNull()
    {
        var input = InputDef("n", new NumberSelector { Min = -100, Max = 0, Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, -15.0);

        error.Should().BeNull(
            "-15 is on the {-100, -95, …, -15, …} grid anchored at min=-100");
    }

    [Fact]
    public void Negative_Value_Misaligned_FromNegativeMin_ReturnsStepMisaligned()
    {
        var input = InputDef("n", new NumberSelector { Min = -100, Max = 0, Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, -13.0);

        error.Should().Be("number.step_misaligned",
            "-13 is not on the {-100, -95, …, -15, -10, …} grid");
    }

    [Fact]
    public void VerySmallStep_AlignedValue_NotSwallowedByTolerance_ReturnsNull()
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 1, Step = 0.0001 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 0.0001);

        error.Should().BeNull(
            "step=0.0001 is well above the 1e-9 tolerance, so 0.0001 (1 × step) must align");
    }

    [Fact]
    public void ValueAtMaxBoundary_StepAligned_ReturnsNull()
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 100, Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 100.0);

        error.Should().BeNull("value at max is on the step grid when (max-min) % step == 0");
    }

    [Fact]
    public void RangeCheck_FiresBeforeStepCheck_NotShadowed()
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 100, Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 150.0);

        error.Should().Be("number.above_max",
            "the existing min/max branch must short-circuit before the new step branch " +
            "(spec nominal code was number.out_of_range; the actual existing codes are " +
            "number.below_min / number.above_max).");
    }

    [Fact]
    public void NoMin_StepAnchoredAtZero_AlignedValue_ReturnsNull()
    {
        var input = InputDef("n", new NumberSelector { Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 15.0);

        error.Should().BeNull(
            "when min is null, the step grid anchors at 0; 15 is a multiple of 5");
    }

    private static BlueprintInputDefinition InputDef(string name, SelectorBase selector, bool required = true) =>
        new()
        {
            Name = name,
            Label = name,
            Required = required,
            Selector = selector,
        };
}
