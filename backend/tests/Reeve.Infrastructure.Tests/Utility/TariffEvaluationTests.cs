using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Tests.Utility.Hours;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class TariffEvaluationTests
{
    private readonly Dictionary<Guid, MeterUse> _use = [];
    private readonly IFormulaEngine _formulaEngine = Substitute.For<IFormulaEngine>();
    private readonly IScheduledCoefficientResolver _coefficientResolver = Substitute.For<IScheduledCoefficientResolver>();
    private readonly ILogger<TariffEvaluationService> _logger = Substitute.For<ILogger<TariffEvaluationService>>();
    private readonly TariffEvaluationService _service;

    public TariffEvaluationTests()
    {
        _service = new TariffEvaluationService(_formulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);
    }

    [Fact]
    public void Evaluate_SimpleComponents_OverOneBillingPeriod_ChargeTheFixedFeeOnce()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1, TariffMode.SimpleComponents, DateTimeOffset.UtcNow);

        var components = (List<TariffComponent>)typeof(TariffPlan).GetField("components", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(plan)!;
        components.Add(new TariffComponent(Guid.NewGuid(), plan.Id, "Energy", TariffComponentType.PerUsage, "usage", "rate", null, "kWh"));
        components.Add(new TariffComponent(Guid.NewGuid(), plan.Id, "Subscription", TariffComponentType.FixedPerBillingPeriod, null, null, 15.0, "PLN"));

        var variables = (List<TariffVariable>)typeof(TariffPlan).GetField("variables", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(plan)!;
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, "{\"MeterId\": \"00000000-0000-0000-0000-000000000001\"}"));
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.Constant, "PLN/kWh", 0.85, null));

        var meter = new UtilityMeter(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Meter", UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

        _use[meter.Id] = Profiles.Points(meter, (from, 100));

        var result = _service.Evaluate(plan, from, to, meters, _use);

        result.VariableCost.Should().Be(85.0);
        result.FixedCost.Should().Be(15.0);
        result.TotalCost.Should().Be(100.0);
    }

    [Fact]
    public void Evaluate_AdvancedFormula_NoScheduledVariables_OverOneBillingPeriod_EvaluatesOnce()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1, TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);

        var formula = new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "subscription");
        plan.SetFormula(formula);

        var variables = (List<TariffVariable>)typeof(TariffPlan).GetField("variables", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(plan)!;
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, "{\"MeterId\": \"00000000-0000-0000-0000-000000000001\"}"));
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.Constant, "PLN/kWh", 0.85, null));
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "subscription", TariffVariableKind.Constant, "PLN", 15.0, null));

        var meter = new UtilityMeter(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Meter", UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

        _use[meter.Id] = Profiles.Points(meter, (from, 100));

        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(85.0);
        _formulaEngine.Evaluate("subscription", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(15.0);

        var result = _service.Evaluate(plan, from, to, meters, _use);

        result.VariableCost.Should().Be(85.0);
        result.FixedCost.Should().Be(15.0);
        _formulaEngine.Received(1).Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>());
        _formulaEngine.Received(1).Evaluate("subscription", Arg.Any<IReadOnlyDictionary<string, double>>());
    }

    [Fact]
    public void Evaluate_AdvancedFormula_ScheduledVariables_EvaluatesInBuckets()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1, TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);

        var formula = new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0");
        plan.SetFormula(formula);

        var variables = (List<TariffVariable>)typeof(TariffPlan).GetField("variables", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(plan)!;
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, "{\"MeterId\": \"00000000-0000-0000-0000-000000000001\"}"));
        var rateVar = new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.ScheduledCoefficient, "PLN/kWh", 1.0, null);
        variables.Add(rateVar);

        var meter = new UtilityMeter(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Meter", UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(2);
        var midpoint1 = from.AddHours(0.5);
        var midpoint2 = from.AddHours(1.5);
        var boundary = from.AddHours(1);

        _use[meter.Id] = Profiles.Read(meter, from, to, (from.AddMinutes(30), 10), (from.AddMinutes(90), 30));

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, boundary, to]);

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), midpoint1, Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(0.5, []));
        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), midpoint2, Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        _formulaEngine.Evaluate("usage * rate", Arg.Is<IReadOnlyDictionary<string, double>>(d => d["usage"] == 0))
            .Returns(0.0);
        _formulaEngine.Evaluate("usage * rate", Arg.Is<IReadOnlyDictionary<string, double>>(d => d["usage"] == 20 && d["rate"] == 1.0))
            .Returns(20.0);
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(0.0);

        var result = _service.Evaluate(plan, from, to, meters, _use);

        result.VariableCost.Should().Be(20.0);
        result.FixedCost.Should().Be(0.0);
    }

    [Theory]
    [InlineData(false, UsageQualityFlag.MissingSamples)]
    [InlineData(true, UsageQualityFlag.HistoryPending)]
    public void Evaluate_AdvancedFormula_AMeterWithoutFigures_PropagatesItsQualityFlag(bool pending, UsageQualityFlag flag)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1, TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);

        var formula = new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0");
        plan.SetFormula(formula);

        var variables = (List<TariffVariable>)typeof(TariffPlan).GetField("variables", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(plan)!;
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, "{\"MeterId\": \"00000000-0000-0000-0000-000000000001\"}"));
        variables.Add(new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.Constant, "PLN/kWh", 1.0, null));

        var meter = new UtilityMeter(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Meter", UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);
        var meters = new[] { meter };

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        _use[meter.Id] = pending
            ? MeterUse.Pending(meter.MeasurementKind, meter.Unit)
            : Profiles.Read(meter, from, to);

        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(0.0);
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(0.0);

        var result = _service.Evaluate(plan, from, to, meters, _use);

        result.QualityWarnings.Should().Contain($"Meter '{meter.Name}': {UsageQualityFlagDescriptions.Describe(flag)}");
    }
}
