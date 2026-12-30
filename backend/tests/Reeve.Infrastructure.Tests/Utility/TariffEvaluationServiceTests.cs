using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class TariffEvaluationServiceTests
{
    private readonly IConsumptionCalculationService _consumptionService = Substitute.For<IConsumptionCalculationService>();
    private readonly IFormulaEngine _formulaEngine = Substitute.For<IFormulaEngine>();
    private readonly IScheduledCoefficientResolver _coefficientResolver = Substitute.For<IScheduledCoefficientResolver>();
    private readonly ILogger<TariffEvaluationService> _logger = Substitute.For<ILogger<TariffEvaluationService>>();
    private readonly TariffEvaluationService _service;

    private static readonly Guid MeterId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public TariffEvaluationServiceTests()
    {
        _service = new TariffEvaluationService(_consumptionService, _formulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);
    }

    private static TariffVariable Variable(TariffPlan plan, string name, TariffVariableKind kind, double? constant = null, string? mapping = null)
        => new(Guid.NewGuid(), plan.Id, name, kind, null, constant, mapping);

    private static UtilityMeter CumulativeMeter()
        => new(MeterId, "Meter", UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh",
               MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);

    [Fact]
    public async Task EvaluateAsync_Buckets_CumulativeCounter_IncludesAnchorAtBucketBoundary()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(2);
        var boundary = from.AddHours(1);

        var samples = new List<SamplePoint>
        {
            new(from, 100),
            new(from.AddMinutes(30), 110),
            new(from.AddMinutes(90), 140),
        };

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, boundary, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(samples);

        _consumptionService
            .Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(ci => ConsumptionCalculator.Calculate(
                (IReadOnlyList<SamplePoint>)ci[0], meter.MeasurementKind, meter.Unit));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(ci => ((IReadOnlyDictionary<string, double>)ci[1])["usage"] *
                           ((IReadOnlyDictionary<string, double>)ci[1])["rate"]);
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().Be(40.0);
    }

    [Fact]
    public async Task EvaluateAsync_CancelledDuringScheduledBuckets_StopsBeforeTheNextBucket()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        var meter = CumulativeMeter();

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([.. Enumerable.Range(0, 25).Select(h => from.AddHours(h))]);
        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));
        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0), new(to, 24) });

        using var cancellation = new CancellationTokenSource();
        var bucketsMeasured = 0;
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), Arg.Any<MeasurementKind>(), Arg.Any<string>())
            .Returns(_ =>
            {
                bucketsMeasured++;
                cancellation.Cancel();
                return new UsageResult(1, 1, "kWh", [UsageQualityFlag.Ok]);
            });

        var action = async () => await _service.EvaluateAsync(plan, from, to, [meter], ct: cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
        bucketsMeasured.Should().Be(1);
    }

    [Theory]
    [InlineData("Europe/Warsaw", 5.0)]
    [InlineData("Etc/UTC", 10.0)]
    public async Task EvaluateAsync_NightRate_AppliesToTheNightHoursOfTheHomeZone(string homeZone, double expectedCost)
    {
        var (plan, rate) = SimpleScheduledPlan(mapping: null);
        rate.AddRule(new ScheduledCoefficientRule(Guid.NewGuid(), rate.Id, 0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.5, null, null));
        var home = HomeConfigs.Of(new HomeConfig("Home", null, null, 100, homeZone, null, null));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), home, TimeProvider.System, _logger);
        var meter = CumulativeMeter();
        var from = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from.AddHours(21), 100), new(from.AddHours(22), 110) });
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(ci => ConsumptionCalculator.Calculate((IReadOnlyList<SamplePoint>)ci[0], meter.MeasurementKind, meter.Unit));

        var result = await service.EvaluateAsync(plan, from, to, [meter]);

        result.VariableCost.Should().BeApproximately(expectedCost, 1e-9,
            "10 kWh drawn between 21:00 and 22:00 UTC fall in the 22:00-06:00 night window only on a UTC+1 wall clock");
    }

    [Fact]
    public async Task EvaluateAsync_WeekdayNightRate_EndsAtTheHomeMidnightBeforeSaturday()
    {
        var (plan, rate) = SimpleScheduledPlan(mapping: null);
        const byte MondayToFriday = 0b0111110;
        rate.AddRule(new ScheduledCoefficientRule(Guid.NewGuid(), rate.Id, 0, MondayToFriday, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.5, null, null));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), WarsawHome, TimeProvider.System, _logger);
        var meter = CumulativeMeter();
        var from = new DateTimeOffset(2026, 1, 16, 12, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint>
            {
                new(from.AddHours(9), 100), new(from.AddHours(10), 110), new(from.AddHours(11), 110), new(from.AddHours(12), 120)
            });
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(ci => ConsumptionCalculator.Calculate((IReadOnlyList<SamplePoint>)ci[0], meter.MeasurementKind, meter.Unit));

        var result = await service.EvaluateAsync(plan, from, to, [meter]);

        result.VariableCost.Should().BeApproximately(10 * 0.5 + 10 * 1.0, 1e-9,
            "Friday 22:00-23:00 in Warsaw is a weekday night, Saturday 00:00-01:00 is not");
    }

    [Theory]
    [InlineData("days_in_period")]
    [InlineData("elapsed_days")]
    public async Task EvaluateAsync_PeriodDaysOverTheSpringChange_CountTheShortDayAsAWholeDay(string variableName)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 28,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "0", variableName));
        plan.AddVariable(Variable(plan, variableName, TariffVariableKind.BillingPeriodValue));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), WarsawHome, TimeProvider.System, _logger);
        var from = new DateTimeOffset(2026, 3, 27, 23, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 3, 29, 22, 0, 0, TimeSpan.Zero);

        var result = await service.EvaluateAsync(plan, from, to, [], fixedCostOnly: true);

        result.FixedCost.Should().BeApproximately(2.0, 1e-9, "28 and 29 March are two days in Warsaw although 29 March has 23 hours");
    }

    [Theory]
    [InlineData(1, 1, 1, 4, 1, 3.0)]
    [InlineData(15, 1, 15, 2, 15, 1.0)]
    [InlineData(1, 4, 1, 4, 16, 0.5)]
    public async Task EvaluateAsync_FixedPerBillingPeriod_IsChargedOncePerPeriodAndPartlyForAPartialOne(
        int billingDay, int fromMonth, int fromDay, int toMonth, int toDay, double periods)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, billingDay,
            TariffMode.SimpleComponents, DateTimeOffset.UtcNow);
        plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Standing", TariffComponentType.FixedPerBillingPeriod, null, null, 10.0, null));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System, _logger);
        var from = new DateTimeOffset(2026, fromMonth, fromDay, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, toMonth, toDay, 0, 0, 0, TimeSpan.Zero);

        var result = await service.EvaluateAsync(plan, from, to, [], fixedCostOnly: true);

        result.FixedCost.Should().BeApproximately(10.0 * periods, 1e-9);
    }

    [Theory]
    [InlineData(1, 1, 2, 1, 1.0)]
    [InlineData(1, 1, 4, 1, 3.0)]
    [InlineData(2, 15, 3, 1, 0.5)]
    [InlineData(2, 1, 3, 1, 1.0)]
    public async Task EvaluateAsync_FixedPerMonth_ChargesEachCalendarMonthByTheShareOfItCovered(
        int fromMonth, int fromDay, int toMonth, int toDay, double months)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.SimpleComponents, DateTimeOffset.UtcNow);
        plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Standing", TariffComponentType.FixedPerMonth, null, null, 10.0, null));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System, _logger);
        var from = new DateTimeOffset(2026, fromMonth, fromDay, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, toMonth, toDay, 0, 0, 0, TimeSpan.Zero);

        var result = await service.EvaluateAsync(plan, from, to, [], fixedCostOnly: true);

        result.FixedCost.Should().BeApproximately(10.0 * months, 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_FixedFormula_OverThreeBillingPeriods_ChargesEachPeriodWithItsOwnDays()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "0", "subscription + daily * days_in_period"));
        plan.AddVariable(Variable(plan, "subscription", TariffVariableKind.Constant, constant: 20.0));
        plan.AddVariable(Variable(plan, "daily", TariffVariableKind.Constant, constant: 1.0));
        plan.AddVariable(Variable(plan, "days_in_period", TariffVariableKind.BillingPeriodValue));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System, _logger);
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);

        var result = await service.EvaluateAsync(plan, from, to, [], fixedCostOnly: true);

        result.FixedCost.Should().BeApproximately(3 * 20.0 + (31 + 28 + 31), 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_FixedPerDayOverTheSpringChange_ChargesTheShortDayInFull()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.SimpleComponents, DateTimeOffset.UtcNow);
        plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Standing", TariffComponentType.FixedPerDay, null, null, 2.0, null));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), WarsawHome, TimeProvider.System, _logger);
        var from = new DateTimeOffset(2026, 3, 28, 23, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 3, 29, 22, 0, 0, TimeSpan.Zero);

        var result = await service.EvaluateAsync(plan, from, to, [], fixedCostOnly: true);

        result.FixedCost.Should().BeApproximately(2.0, 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_UnresolvableHomeZone_IsLoggedAndEvaluatedInUtc()
    {
        var logger = Substitute.For<ILogger<TariffEvaluationService>>();
        var zoneId = $"Nowhere/{Guid.NewGuid():N}";
        var home = HomeConfigs.Of(new HomeConfig("Home", null, null, 100, zoneId, null, null));
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.SimpleComponents, DateTimeOffset.UtcNow);
        plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Standing", TariffComponentType.FixedPerDay, null, null, 1.0, null));
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), new ScheduledCoefficientResolver(), home, TimeProvider.System, logger);
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var result = await service.EvaluateAsync(plan, from, from.AddHours(12), [], fixedCostOnly: true);

        result.FixedCost.Should().BeApproximately(0.5, 1e-9);
        logger.Received(1).Log(LogLevel.Error, Arg.Any<EventId>(), Arg.Any<Arg.AnyType>(), Arg.Any<Exception?>(), Arg.Any<Func<Arg.AnyType, Exception?, string>>());
    }

    private static IFeatureConfig<HomeConfig> WarsawHome =>
        HomeConfigs.Of(new HomeConfig("Home", null, null, 100, "Europe/Warsaw", null, null));

    [Fact]
    public async Task EvaluateAsync_Buckets_AdditivePerPeriodTerm_AppliedExactlyOnce()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate + service_fee", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        plan.AddVariable(Variable(plan, "service_fee", TariffVariableKind.Constant, constant: 5.0));

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(3);
        var b1 = from.AddHours(1);
        var b2 = from.AddHours(2);

        var samples = new List<SamplePoint> { new(from, 0) };

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, b1, b2, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(samples);

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(2, 2, "kWh", [UsageQualityFlag.Ok]));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        _formulaEngine.Evaluate("usage * rate + service_fee", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(ci =>
            {
                var d = (IReadOnlyDictionary<string, double>)ci[1];
                d.TryGetValue("service_fee", out var fee);
                return d["usage"] * d["rate"] + fee;
            });
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().Be(11.0);
    }

    [Fact]
    public async Task EvaluateAsync_Buckets_MultiplicativePerPeriodTerm_KeepsRealValueInEveryBucket()
    {
        var realFormulaEngine = new FormulaEngine();
        var service = new TariffEvaluationService(_consumptionService, realFormulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);

        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate * vat", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        plan.AddVariable(Variable(plan, "vat", TariffVariableKind.Constant, constant: 1.23));

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(3);
        var b1 = from.AddHours(1);
        var b2 = from.AddHours(2);

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, b1, b2, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0) });

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(2, 2, "kWh", [UsageQualityFlag.Ok]));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        var result = await service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().BeApproximately(7.38, 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_Buckets_DivisivePerPeriodTerm_ProducesFiniteTotal()
    {
        var realFormulaEngine = new FormulaEngine();
        var service = new TariffEvaluationService(_consumptionService, realFormulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);

        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate / days_in_period", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        plan.AddVariable(Variable(plan, "days_in_period", TariffVariableKind.BillingPeriodValue));

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(3);
        var b1 = from.AddDays(1);
        var b2 = from.AddDays(2);

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, b1, b2, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0) });

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(2, 2, "kWh", [UsageQualityFlag.Ok]));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(6.0, []));

        var result = await service.EvaluateAsync(plan, from, to, meters);

        double.IsNaN(result.VariableCost).Should().BeFalse("dividing by a zeroed per-period term yields NaN");
        result.VariableCost.Should().BeApproximately(12.0, 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_Buckets_AdditivePerPeriodTerm_RealEngine_AppliedExactlyOnce()
    {
        var realFormulaEngine = new FormulaEngine();
        var service = new TariffEvaluationService(_consumptionService, realFormulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);

        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate + service_fee", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        plan.AddVariable(Variable(plan, "service_fee", TariffVariableKind.Constant, constant: 5.0));

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(3);
        var b1 = from.AddHours(1);
        var b2 = from.AddHours(2);

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, b1, b2, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0) });

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(2, 2, "kWh", [UsageQualityFlag.Ok]));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        var result = await service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().BeApproximately(11.0, 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_Buckets_AdditiveTermCoupledToSeededPeriodVar_AppliedOnceWithRealContext()
    {
        var realFormulaEngine = new FormulaEngine();
        var service = new TariffEvaluationService(_consumptionService, realFormulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);

        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate * vat + service_fee * vat", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        plan.AddVariable(Variable(plan, "service_fee", TariffVariableKind.Constant, constant: 5.0));
        plan.AddVariable(Variable(plan, "vat", TariffVariableKind.Constant, constant: 1.23));

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(3);
        var b1 = from.AddHours(1);
        var b2 = from.AddHours(2);

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, b1, b2, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0) });

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(2, 2, "kWh", [UsageQualityFlag.Ok]));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        var result = await service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().BeApproximately(13.53, 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_Buckets_NonLinearInUsageTerm_NotAliasedAsAdditive()
    {
        var realFormulaEngine = new FormulaEngine();
        var service = new TariffEvaluationService(_consumptionService, realFormulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);

        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate + service_fee * abs(usage - 1.5)", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        plan.AddVariable(Variable(plan, "service_fee", TariffVariableKind.Constant, constant: 5.0));

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(4);
        var b1 = from.AddHours(1);
        var b2 = from.AddHours(2);
        var b3 = from.AddHours(3);

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, b1, b2, b3, to]);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0) });

        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(2, 2, "kWh", [UsageQualityFlag.Ok]));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        var result = await service.EvaluateAsync(plan, from, to, meters);

        result.VariableCost.Should().BeApproximately(18.0, 1e-9);
    }

    [Fact]
    public async Task EvaluateAsync_Buckets_PrefetchedSamples_PrependsPreWindowAnchor()
    {
        var realFormulaEngine = new FormulaEngine();
        var service = new TariffEvaluationService(_consumptionService, realFormulaEngine, _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);

        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));

        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);

        var meter = CumulativeMeter();
        var meters = new[] { meter };

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(2);
        var boundary = from.AddHours(1);

        var preFetched = new Dictionary<Guid, IReadOnlyList<SamplePoint>>
        {
            [meter.Id] = new List<SamplePoint>
            {
                new(from.AddMinutes(-30), 90),
                new(from.AddMinutes(10), 100),
                new(from.AddMinutes(30), 130),
                new(from.AddMinutes(90), 140),
            }
        };

        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, boundary, to]);

        _consumptionService
            .Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(ci => ConsumptionCalculator.Calculate(
                (IReadOnlyList<SamplePoint>)ci[0], meter.MeasurementKind, meter.Unit));

        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        var result = await service.EvaluateAsync(plan, from, to, meters,
            preFetchedSamples: preFetched);

        result.VariableCost.Should().Be(50.0);
    }

    [Fact]
    public async Task EvaluateAsync_MeterQualityFlag_IsReportedAsProseNotTheEnumName()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * 1", "0"));
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));

        var meter = CumulativeMeter();
        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 10), new(to, 20) });
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(10, 10, "kWh", [UsageQualityFlag.CounterResetDetected]));
        _formulaEngine.Evaluate(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, new[] { meter });

        result.QualityWarnings.Should().Contain(w => w.Contains("Meter 'Meter'"),
            "the attribution names which meter is affected");
        result.QualityWarnings.Should().NotContain(w => w.Contains(nameof(UsageQualityFlag.CounterResetDetected)),
            "the enum name is not a sentence a user can act on");
        result.QualityWarnings.Should().Contain(w => w.Contains("reset", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EvaluateAsync_UnmappedMeasuredUsage_PricesTheMeterBeingEvaluated()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage));
        plan.AddVariable(Variable(plan, "rate", TariffVariableKind.Constant, constant: 2.0));

        var meter = CumulativeMeter();
        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0), new(to, 7) });
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(7, 7, "kWh", [UsageQualityFlag.Ok]));
        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(ci => ((IReadOnlyDictionary<string, double>)ci[1])["usage"] *
                           ((IReadOnlyDictionary<string, double>)ci[1])["rate"]);
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, new[] { meter });

        result.VariableCost.Should().Be(14.0, "7 kWh at a rate of 2 is 14");
        result.QualityWarnings.Should().NotContain(w => w.Contains("No meter resolved"));
    }

    [Theory]
    [InlineData("usage * rate + 0.5", true)]
    [InlineData("max(usage * rate, 0.5)", true)]
    [InlineData("usage * rate + calc * 3", true)]
    [InlineData("usage * rate + 0.5 + calc", false)]
    public async Task A_calculated_usage_row_converted_to_a_fixed_zero_costs_what_the_stored_row_cost(string expression, bool timeOfDay)
    {
        const int StoredCalculatedUsageKind = 1;
        var service = new TariffEvaluationService(_consumptionService, new FormulaEngine(), _coefficientResolver, HomeConfigs.Default, TimeProvider.System, _logger);
        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(3);
        var meter = CumulativeMeter();
        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, from.AddHours(1), from.AddHours(2), to]);
        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0) });
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(2, 2, "kWh", [UsageQualityFlag.Ok]));
        _coefficientResolver.Resolve(Arg.Any<TariffVariable>(), Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(1.0, []));

        async Task<double> CostWith(TariffVariableKind calcKind, double? calcValue)
        {
            var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
                TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
            plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, expression, "0"));
            plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage));
            plan.AddVariable(Variable(plan, "rate", timeOfDay ? TariffVariableKind.ScheduledCoefficient : TariffVariableKind.Constant, constant: 1.0));
            plan.AddVariable(Variable(plan, "calc", calcKind, constant: calcValue));
            return (await service.EvaluateAsync(plan, from, to, [meter])).VariableCost;
        }

        var stored = await CostWith((TariffVariableKind)StoredCalculatedUsageKind, null);
        var converted = await CostWith(TariffVariableKind.Constant, 0);

        converted.Should().Be(stored);
        stored.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task EvaluateAsync_UnmappedMeasuredUsage_SumsEveryMeterHandedIn()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage));
        plan.AddVariable(Variable(plan, "rate", TariffVariableKind.Constant, constant: 1.0));

        var a = CumulativeMeter();
        var b = new UtilityMeter(Guid.Parse("00000000-0000-0000-0000-000000000002"), "Meter B",
            UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh", MeasurementKind.CumulativeCounter,
            null, null, true, null, DateTimeOffset.UtcNow);

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);

        _consumptionService.GetSamplesAsync(a, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0), new(to, 4) });
        _consumptionService.GetSamplesAsync(b, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0), new(to, 6) });
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), Arg.Any<MeasurementKind>(), Arg.Any<string>())
            .Returns(ci => new UsageResult(0, ((IReadOnlyList<SamplePoint>)ci[0])[^1].NumericValue, "kWh",
                                           [UsageQualityFlag.Ok]));
        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(ci => ((IReadOnlyDictionary<string, double>)ci[1])["usage"] *
                           ((IReadOnlyDictionary<string, double>)ci[1])["rate"]);
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, new[] { a, b });

        result.VariableCost.Should().Be(10.0, "4 + 6 kWh at a rate of 1");
    }

    [Fact]
    public async Task EvaluateAsync_MappedMeasuredUsage_StillPinsToTheNamedMeter()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage,
            mapping: $"{{\"MeterId\": \"{MeterId}\"}}"));
        plan.AddVariable(Variable(plan, "rate", TariffVariableKind.Constant, constant: 1.0));

        var mapped = CumulativeMeter();
        var other = new UtilityMeter(Guid.Parse("00000000-0000-0000-0000-000000000003"), "Other",
            UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh", MeasurementKind.CumulativeCounter,
            null, null, true, null, DateTimeOffset.UtcNow);

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);

        _consumptionService.GetSamplesAsync(mapped, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new(from, 0), new(to, 5) });
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), Arg.Any<MeasurementKind>(), Arg.Any<string>())
            .Returns(new UsageResult(5, 5, "kWh", [UsageQualityFlag.Ok]));
        _formulaEngine.Evaluate("usage * rate", Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(ci => ((IReadOnlyDictionary<string, double>)ci[1])["usage"] *
                           ((IReadOnlyDictionary<string, double>)ci[1])["rate"]);
        _formulaEngine.Evaluate("0", Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, new[] { mapped, other });

        result.VariableCost.Should().Be(5.0, "only the mapped meter counts");
        await _consumptionService.DidNotReceive().GetSamplesAsync(other, from, to, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EvaluateAsync_MappingNamesAnAbsentMeter_StillWarnsAndPricesZero()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage,
            mapping: "{\"MeterId\": \"00000000-0000-0000-0000-0000000000ff\"}"));
        plan.AddVariable(Variable(plan, "rate", TariffVariableKind.Constant, constant: 1.0));

        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        _formulaEngine.Evaluate(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, new[] { CumulativeMeter() });

        result.QualityWarnings.Should().Contain(w => w.Contains("No meter resolved"),
            "a mapping that names a meter which is not there is a configuration error, not a per-meter variable");
    }

    [Fact]
    public async Task EvaluateAsync_SimplePerScheduledUsage_UnmappedVariable_PricesEveryMeterHandedIn()
    {
        var (plan, rateVar) = SimpleScheduledPlan(mapping: null);
        var a = CumulativeMeter();
        var b = new UtilityMeter(Guid.Parse("00000000-0000-0000-0000-000000000002"), "Meter B",
            UtilityType.Electricity, Guid.NewGuid(), "Energy", "kWh", MeasurementKind.CumulativeCounter,
            null, null, true, null, DateTimeOffset.UtcNow);
        var (from, to) = ArrangeOneBucketAtRateTwo(rateVar, (a, 4), (b, 6));

        var result = await _service.EvaluateAsync(plan, from, to, new[] { a, b });

        result.VariableCost.Should().Be(20.0, "4 + 6 kWh at a rate of 2");
        result.QualityWarnings.Should().NotContain(w => w.Contains("No meter resolved"));
    }

    [Fact]
    public async Task EvaluateAsync_SimplePerScheduledUsage_MappingNamesAnAbsentMeter_WarnsAndPricesZero()
    {
        var (plan, rateVar) = SimpleScheduledPlan(mapping: "{\"meterId\": \"00000000-0000-0000-0000-0000000000ff\"}");
        var meter = CumulativeMeter();
        var (from, to) = ArrangeOneBucketAtRateTwo(rateVar, (meter, 4));

        var result = await _service.EvaluateAsync(plan, from, to, new[] { meter });

        result.VariableCost.Should().Be(0.0);
        result.QualityWarnings.Should().Contain("No meter resolved for variable 'usage'. Using 0.");
    }

    [Fact]
    public async Task EvaluateAsync_BucketedAdvanced_MappingNamesAnAbsentMeter_Warns()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.AdvancedFormula, DateTimeOffset.UtcNow);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage,
            mapping: "{\"MeterId\": \"00000000-0000-0000-0000-0000000000ff\"}"));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        var (from, to) = ArrangeOneBucketAtRateTwo(rateVar);
        _formulaEngine.Evaluate(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, double>>()).Returns(0.0);

        var result = await _service.EvaluateAsync(plan, from, to, new[] { CumulativeMeter() });

        result.QualityWarnings.Should().Contain("No meter resolved for variable 'usage'. Using 0.");
    }

    private static (TariffPlan Plan, TariffVariable Rate) SimpleScheduledPlan(string? mapping)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1,
            TariffMode.SimpleComponents, DateTimeOffset.UtcNow);
        plan.AddVariable(Variable(plan, "usage", TariffVariableKind.MeasuredUsage, mapping: mapping));
        var rateVar = Variable(plan, "rate", TariffVariableKind.ScheduledCoefficient, constant: 1.0);
        plan.AddVariable(rateVar);
        plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Energy", TariffComponentType.PerScheduledUsage,
            "usage", "rate", null, "kWh"));
        return (plan, rateVar);
    }

    private (DateTimeOffset From, DateTimeOffset To) ArrangeOneBucketAtRateTwo(
        TariffVariable rateVar, params (UtilityMeter Meter, double Usage)[] readings)
    {
        var from = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        _coefficientResolver.SplitIntoBuckets(from, to, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<TimeZoneInfo>(), Arg.Any<CancellationToken>())
            .Returns([from, to]);
        _coefficientResolver.Resolve(rateVar, Arg.Any<IReadOnlyList<ScheduledCoefficientRule>>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeZoneInfo>())
            .Returns(new CoefficientResolutionResult(2.0, []));
        foreach (var (meter, usage) in readings)
        {
            _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
                .Returns(new List<SamplePoint> { new(from, 0), new(to, usage) });
        }
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), Arg.Any<MeasurementKind>(), Arg.Any<string>())
            .Returns(ci => new UsageResult(0, ((IReadOnlyList<SamplePoint>)ci[0])[^1].NumericValue, "kWh",
                                           [UsageQualityFlag.Ok]));
        return (from, to);
    }
}
