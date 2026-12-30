using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class TariffWindowWarningTests
{
    private const double DayRate = 1;
    private const double NightRate = 2;

    private static readonly DateTimeOffset Midnight = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NightStart = Midnight.AddHours(22);
    private static readonly DateTimeOffset EndOfDay = Midnight.AddDays(1);

    private readonly FakeTimeProvider clock = new();
    private readonly IConsumptionCalculationService consumption = Substitute.For<IConsumptionCalculationService>();

    public static TheoryData<TariffMode, MeasurementKind> EveryPath => new MatrixTheoryData<TariffMode, MeasurementKind>(
        [TariffMode.SimpleComponents, TariffMode.AdvancedFormula],
        [MeasurementKind.CumulativeCounter, MeasurementKind.DeltaUsage, MeasurementKind.InstantaneousPower]);

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task A_window_that_has_not_begun_raises_no_warning(TariffMode mode, MeasurementKind kind)
    {
        var result = await EvaluateTodayAsync(mode, kind, now: Midnight.AddHours(14), lastReadingHour: 14);

        result.QualityWarnings.Should().BeEmpty();
        result.VariableCost.Should().BeApproximately(14 * DayRate, 1e-9);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task A_window_that_begins_this_moment_raises_no_warning(TariffMode mode, MeasurementKind kind)
    {
        var result = await EvaluateTodayAsync(mode, kind, now: NightStart, lastReadingHour: 21);

        result.QualityWarnings.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task The_running_window_warns_when_it_has_no_reading_yet(TariffMode mode, MeasurementKind kind)
    {
        var result = await EvaluateTodayAsync(mode, kind, now: NightStart.AddMinutes(90), lastReadingHour: 21);

        result.QualityWarnings.Should().Contain(SilenceWarning(kind));
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task The_running_window_with_readings_raises_no_warning(TariffMode mode, MeasurementKind kind)
    {
        var result = await EvaluateTodayAsync(mode, kind, now: NightStart.AddMinutes(90), lastReadingHour: 23);

        result.QualityWarnings.Should().BeEmpty();
        result.VariableCost.Should().BeGreaterThan(21 * DayRate);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task A_past_window_without_readings_warns(TariffMode mode, MeasurementKind kind)
    {
        var result = await EvaluateTodayAsync(mode, kind, now: EndOfDay.AddHours(1), lastReadingHour: 21);

        result.QualityWarnings.Should().Contain(SilenceWarning(kind));
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task The_cost_does_not_depend_on_whether_a_window_has_begun(TariffMode mode, MeasurementKind kind)
    {
        var before = await EvaluateTodayAsync(mode, kind, now: Midnight.AddHours(14), lastReadingHour: 23, "max(usage * rate, 5)");
        var after = await EvaluateTodayAsync(mode, kind, now: EndOfDay, lastReadingHour: 23, "max(usage * rate, 5)");

        before.VariableCost.Should().BeGreaterThan(21 * DayRate).And.Be(after.VariableCost);
    }

    private static string SilenceWarning(MeasurementKind kind) =>
        $"Meter 'Plug': {UsageQualityFlagDescriptions.Describe(
            kind == MeasurementKind.CumulativeCounter ? UsageQualityFlag.SparseSamples : UsageQualityFlag.MissingSamples)}";

    private async Task<TariffEvaluationResult> EvaluateTodayAsync(
        TariffMode mode,
        MeasurementKind kind,
        DateTimeOffset now,
        int lastReadingHour,
        string expression = "usage * rate")
    {
        clock.SetUtcNow(now);
        var meter = new UtilityMeter(Guid.NewGuid(), "Plug", UtilityType.Electricity, Guid.NewGuid(), "Energy",
            kind == MeasurementKind.InstantaneousPower ? "W" : "kWh", kind, null, null, true, null, Midnight);
        consumption.GetSamplesAsync(meter, Midnight, EndOfDay, Arg.Any<CancellationToken>()).Returns(HourlyReadings(kind, lastReadingHour));
        consumption.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), kind, meter.Unit)
            .Returns(call => ConsumptionCalculator.Calculate(call.Arg<IReadOnlyList<SamplePoint>>(), kind, meter.Unit));
        var service = new TariffEvaluationService(consumption, new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default,
            clock, NullLogger<TariffEvaluationService>.Instance);

        return await service.EvaluateAsync(NightRatePlan(mode, expression), Midnight, EndOfDay, [meter]);
    }

    private static List<SamplePoint> HourlyReadings(MeasurementKind kind, int lastHour) => kind switch
    {
        MeasurementKind.CumulativeCounter => [.. Enumerable.Range(0, lastHour + 1).Select(hour => new SamplePoint(Midnight.AddHours(hour), 100 + hour))],
        MeasurementKind.DeltaUsage => [.. Enumerable.Range(1, lastHour).Select(hour => new SamplePoint(Midnight.AddHours(hour), 1))],
        _ => [.. Enumerable.Range(0, lastHour + 1).Select(hour => new SamplePoint(Midnight.AddHours(hour), 1000))]
    };

    private static TariffPlan NightRatePlan(TariffMode mode, string expression)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "PLN", null, null, 1, mode, Midnight);
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, null, null, null));
        var rate = new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.ScheduledCoefficient, null, DayRate, null);
        rate.AddRule(new ScheduledCoefficientRule(Guid.NewGuid(), rate.Id, 0, 0, new TimeOnly(22, 0), new TimeOnly(0, 0), NightRate, null, null));
        plan.AddVariable(rate);
        if (mode == TariffMode.AdvancedFormula)
            plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, expression, "0"));
        else
            plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Energy", TariffComponentType.PerScheduledUsage, "usage", "rate", null, "kWh"));

        return plan;
    }
}
