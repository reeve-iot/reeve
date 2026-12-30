using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class TariffEvaluationTests
{
    private readonly IConsumptionCalculationService _consumptionService = Substitute.For<IConsumptionCalculationService>();
    private readonly IFormulaEngine _formulaEngine = Substitute.For<IFormulaEngine>();
    private readonly IScheduledCoefficientResolver _coefficientResolver = Substitute.For<IScheduledCoefficientResolver>();
    private readonly ILogger<TariffEvaluationService> _logger = Substitute.For<ILogger<TariffEvaluationService>>();
    private readonly TariffEvaluationService _service;

    public TariffEvaluationTests()
    {
        _service = new TariffEvaluationService(_consumptionService, _formulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);
    }

    [Fact]
    public async Task EvaluateAsync_SimpleComponents_OverOneBillingPeriod_ChargeTheFixedFeeOnce()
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

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SamplePoint>>(new List<SamplePoint>()));

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        var result = await _service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().Be(85.0);
        result.FixedCost.Should().Be(15.0);
        result.TotalCost.Should().Be(100.0);
    }

    [Fact]
    public async Task EvaluateAsync_AdvancedFormula_NoScheduledVariables_OverOneBillingPeriod_EvaluatesOnce()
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

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SamplePoint>>(new List<SamplePoint>()));

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(85.0);
        _formulaEngine.Evaluate("subscription", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(15.0);

        var result = await _service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().Be(85.0);
        result.FixedCost.Should().Be(15.0);
        _formulaEngine.Received(1).Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>());
        _formulaEngine.Received(1).Evaluate("subscription", Arg.Any<IReadOnlyDictionary<string, double>>());
    }

    [Fact]
    public async Task EvaluateAsync_AdvancedFormula_ScheduledVariables_EvaluatesInBuckets()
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

        var samples = new List<SamplePoint>
        {
            new SamplePoint(from.AddMinutes(30), 10),
            new SamplePoint(from.AddMinutes(90), 30)
        };

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, boundary, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(samples);

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(x => {
                var s = (IReadOnlyList<SamplePoint>)x[0];
                if (s.Count < 2) return new UsageResult(0, 0, "kWh", [UsageQualityFlag.Ok]);
                var delta = s[^1].NumericValue - s[0].NumericValue;
                return new UsageResult(delta, delta, "kWh", [UsageQualityFlag.Ok]);
            });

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

        var result = await _service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().Be(20.0);
        result.FixedCost.Should().Be(0.0);
        await _consumptionService.Received(1).GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EvaluateAsync_AdvancedFormula_MissingSamples_PropagatesQualityFlag()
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

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SamplePoint>>(new List<SamplePoint>()));

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(0, 0, "kWh", [UsageQualityFlag.SparseSamples, UsageQualityFlag.MissingSamples]));

        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(0.0);
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, meters);

        result.QualityWarnings.Should().Contain(
            $"Meter '{meter.Name}': {UsageQualityFlagDescriptions.Describe(UsageQualityFlag.SparseSamples)}");
        result.QualityWarnings.Should().Contain(
            $"Meter '{meter.Name}': {UsageQualityFlagDescriptions.Describe(UsageQualityFlag.MissingSamples)}");
    }
}
