using AwesomeAssertions;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class FormulaEngineTests
{
    private readonly FormulaEngine _engine = new();

    private static IReadOnlyDictionary<string, double> Vars(params (string, double)[] pairs) =>
        pairs.ToDictionary(p => p.Item1, p => p.Item2);

    [Fact]
    public void Evaluate_SimpleMultiplyAndAdd_ReturnsCorrectResult()
    {
        var result = _engine.Evaluate("usage_kwh * rate + fixed_fee",
            Vars(("usage_kwh", 100), ("rate", 0.85), ("fixed_fee", 28)));

        result.Should().BeApproximately(113.0, 1e-9);
    }

    [Fact]
    public void Evaluate_Parentheses_AreRespected()
    {
        var result = _engine.Evaluate("(a + b) * c",
            Vars(("a", 2), ("b", 3), ("c", 4)));

        result.Should().BeApproximately(20.0, 1e-9);
    }

    [Fact]
    public void Evaluate_UnaryMinus_IsHandled()
    {
        var result = _engine.Evaluate("-a + b", Vars(("a", 3), ("b", 10)));
        result.Should().BeApproximately(7.0, 1e-9);
    }

    [Fact]
    public void Evaluate_FunctionMin_ReturnsMinimum()
    {
        var result = _engine.Evaluate("min(a, b)", Vars(("a", 5), ("b", 3)));
        result.Should().Be(3.0);
    }

    [Fact]
    public void Evaluate_FunctionMax_ReturnsMaximum()
    {
        var result = _engine.Evaluate("max(a, b)", Vars(("a", 5), ("b", 3)));
        result.Should().Be(5.0);
    }

    [Fact]
    public void Evaluate_FunctionRound_RoundsAwayFromZero()
    {
        var result = _engine.Evaluate("round(x)", Vars(("x", 2.5)));
        result.Should().Be(3.0);
    }

    [Fact]
    public void Evaluate_FunctionCeil_CeilsUp()
    {
        var result = _engine.Evaluate("ceil(x)", Vars(("x", 1.1)));
        result.Should().Be(2.0);
    }

    [Fact]
    public void Evaluate_FunctionFloor_FloorsDown()
    {
        var result = _engine.Evaluate("floor(x)", Vars(("x", 1.9)));
        result.Should().Be(1.0);
    }

    [Fact]
    public void Evaluate_FunctionAbs_ReturnsAbsoluteValue()
    {
        var result = _engine.Evaluate("abs(x)", Vars(("x", -7.5)));
        result.Should().Be(7.5);
    }

    [Fact]
    public void Evaluate_DivisionByZero_ReturnsNaN()
    {
        var result = _engine.Evaluate("a / b", Vars(("a", 10), ("b", 0)));
        result.Should().Be(double.NaN);
    }

    [Fact]
    public void Evaluate_UnknownVariable_ThrowsFormulaEvaluationException()
    {
        var act = () => _engine.Evaluate("x + y", Vars(("x", 1)));
        act.Should().Throw<FormulaEvaluationException>().WithMessage("*'y'*");
    }

    [Fact]
    public void Parse_InvalidSyntax_ReturnsIsValidFalse()
    {
        var result = _engine.Parse("a +* b");
        result.IsValid.Should().BeFalse();
        result.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public void Parse_UnclosedParenthesis_ReturnsIsValidFalse()
    {
        var result = _engine.Parse("(a + b");
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void Parse_UnexpectedCharacter_ReturnsIsValidFalse()
    {
        var result = _engine.Parse("a % b");
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainMatch("*Unexpected character*");
    }

    [Fact]
    public void Parse_UnsupportedFunction_ReturnsIsValidFalse()
    {
        var result = _engine.Parse("eval(x)");
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainMatch("*eval*");
    }

    [Fact]
    public void Parse_ValidExpression_DetectsAllVariables()
    {
        var result = _engine.Parse("usage_kwh * energy_rate + fixed_fee");
        result.IsValid.Should().BeTrue();
        result.DetectedVariables.Should().BeEquivalentTo(["usage_kwh", "energy_rate", "fixed_fee"]);
    }

    [Fact]
    public void Parse_FunctionArgs_IncludesVariablesFromArgs()
    {
        var result = _engine.Parse("min(a, b) + c");
        result.IsValid.Should().BeTrue();
        result.DetectedVariables.Should().BeEquivalentTo(["a", "b", "c"]);
    }

    [Fact]
    public void Evaluate_ElectricityFormula_ReturnsCorrectCost()
    {
        var result = _engine.Evaluate("usage_kwh * energy_rate + fixed_fee",
            Vars(("usage_kwh", 420), ("energy_rate", 0.82), ("fixed_fee", 28)));

        result.Should().BeApproximately(372.40, 1e-9);
    }

    [Fact]
    public void Evaluate_GasFormula_ReturnsCorrectCost()
    {
        var result = _engine.Evaluate("usage_m3 * conversion_factor * gas_rate + fixed_fee",
            Vars(("usage_m3", 50), ("conversion_factor", 10.8), ("gas_rate", 0.22), ("fixed_fee", 25)));

        result.Should().BeApproximately(50 * 10.8 * 0.22 + 25, 1e-9);
    }

    [Fact]
    public void Evaluate_WaterSewageFormula_ReturnsCorrectCost()
    {
        var result = _engine.Evaluate("water_m3 * water_rate + sewage_m3 * sewage_rate + subscription_fee",
            Vars(("water_m3", 10), ("water_rate", 3.5), ("sewage_m3", 10), ("sewage_rate", 2.8), ("subscription_fee", 15)));

        result.Should().BeApproximately(10 * 3.5 + 10 * 2.8 + 15, 1e-9);
    }

    [Fact]
    public void Evaluate_NestedFunctions_AreEvaluatedCorrectly()
    {
        var result = _engine.Evaluate("max(min(a, b), c)",
            Vars(("a", 10), ("b", 5), ("c", 7)));

        result.Should().Be(7.0);
    }

    [Fact]
    public void Evaluate_NumberLiteralsOnly_WorksWithoutVariables()
    {
        var result = _engine.Evaluate("(1 + 2) * 3", new Dictionary<string, double>());
        result.Should().BeApproximately(9.0, 1e-9);
    }

    [Fact]
    public void Evaluate_FunctionWrongArgCount_ThrowsFormulaEvaluationException()
    {
        var act = () => _engine.Evaluate("min(a)", Vars(("a", 1)));
        act.Should().Throw<FormulaEvaluationException>().WithMessage("*min*expects 2*got 1*");
    }

    [Theory]
    [InlineData("usage +")]
    [InlineData("a +** b")]
    [InlineData("(a + b")]
    [InlineData("bogus(a)")]
    public void Evaluate_SyntacticallyInvalidExpression_ThrowsMappedFormulaEvaluationException(string expression)
    {
        var act = () => _engine.Evaluate(expression, Vars(("a", 1), ("b", 2), ("usage", 3)));
        act.Should().Throw<FormulaEvaluationException>(
            because: "a parse failure must surface as the mapped FormulaEvaluationException (400), never an unmapped 500");
    }

    [Fact]
    public void ExtractVariables_ValidExpression_ReturnsVariableNames()
    {
        var vars = _engine.ExtractVariables("a * b + c");
        vars.Should().BeEquivalentTo(["a", "b", "c"]);
    }

    [Fact]
    public void ExtractVariables_InvalidExpression_ThrowsFormulaValidationException()
    {
        var act = () => _engine.ExtractVariables("a +** b");
        act.Should().Throw<FormulaValidationException>();
    }

    [Fact]
    public void Parse_EmptyExpression_ReturnsIsValidFalse()
    {
        var result = _engine.Parse("   ");
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_SubtractionAndDivision_ReturnsCorrectResult()
    {
        var result = _engine.Evaluate("(a - b) / c",
            Vars(("a", 20), ("b", 5), ("c", 3)));
        result.Should().BeApproximately(5.0, 1e-9);
    }

    [Fact]
    public void Parse_VariableNamesWithUnderscores_AreDetected()
    {
        var result = _engine.Parse("usage_kwh_peak + usage_kwh_off_peak");
        result.IsValid.Should().BeTrue();
        result.DetectedVariables.Should().BeEquivalentTo(["usage_kwh_peak", "usage_kwh_off_peak"]);
    }

    [Fact]
    public void Parse_ExpressionExceedingMaxLength_ReturnsInvalid()
    {
        var longExpr = new string('x', FormulaEngine.MaxExpressionLength + 1);
        var result = _engine.Parse(longExpr);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain("Expression too long.");
    }

    [Fact]
    public void Parse_DeeplyNestedExpression_ReturnsInvalid()
    {
        var nestedExpr = new string('(', 65) + "1" + new string(')', 65);
        var result = _engine.Parse(nestedExpr);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain("Expression nesting too deep.");
    }

    [Fact]
    public void Parse_TooManyTokens_ReturnsInvalid()
    {
        var tokens = string.Join("+", Enumerable.Repeat("1", 1025));
        var result = _engine.Parse(tokens);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain("Too many tokens.");
    }

    [Fact]
    public void Parse_LongFlatChain_RejectedViaNodeCap()
    {
        var expr = "1" + string.Concat(Enumerable.Repeat("+1", 600));

        var result = _engine.Parse(expr);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("too complex"));
    }
}
