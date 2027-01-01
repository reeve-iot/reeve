using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Tests.Utility.Hours;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class TariffWindowWarningTests
{
    private const double DayRate = 1;
    private const double NightRate = 2;

    private static readonly DateTimeOffset Midnight = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NightStart = Midnight.AddHours(22);
    private static readonly DateTimeOffset EndOfDay = Midnight.AddDays(1);

    private readonly FakeTimeProvider clock = new();

    public static TheoryData<TariffMode, MeasurementKind> EveryPath => new MatrixTheoryData<TariffMode, MeasurementKind>(
        [TariffMode.SimpleComponents, TariffMode.AdvancedFormula],
        [MeasurementKind.CumulativeCounter, MeasurementKind.DeltaUsage, MeasurementKind.InstantaneousPower]);

    [Theory]
    [MemberData(nameof(EveryPath))]
    public void A_window_that_has_not_begun_raises_no_warning(TariffMode mode, MeasurementKind kind)
    {
        var result = EvaluateToday(mode, kind, now: Midnight.AddHours(14), lastReadingHour: 14);

        result.QualityWarnings.Should().BeEmpty();
        result.VariableCost.Should().BeApproximately(14 * DayRate, 1e-9);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public void A_window_that_begins_this_moment_raises_no_warning(TariffMode mode, MeasurementKind kind)
    {
        var result = EvaluateToday(mode, kind, now: NightStart, lastReadingHour: 21);

        result.QualityWarnings.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public void The_running_window_warns_when_it_has_no_reading_yet(TariffMode mode, MeasurementKind kind)
    {
        var result = EvaluateToday(mode, kind, now: NightStart.AddMinutes(90), lastReadingHour: 21);

        result.QualityWarnings.Should().Contain(SilenceWarning);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public void The_running_window_with_readings_raises_no_warning(TariffMode mode, MeasurementKind kind)
    {
        var result = EvaluateToday(mode, kind, now: NightStart.AddMinutes(90), lastReadingHour: 23);

        result.QualityWarnings.Should().BeEmpty();
        result.VariableCost.Should().BeGreaterThan(21 * DayRate);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public void A_past_window_without_readings_warns(TariffMode mode, MeasurementKind kind)
    {
        var result = EvaluateToday(mode, kind, now: EndOfDay.AddHours(1), lastReadingHour: 21);

        result.QualityWarnings.Should().Contain(SilenceWarning);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public void The_cost_does_not_depend_on_whether_a_window_has_begun(TariffMode mode, MeasurementKind kind)
    {
        var before = EvaluateToday(mode, kind, now: Midnight.AddHours(14), lastReadingHour: 23, "max(usage * rate, 5)");
        var after = EvaluateToday(mode, kind, now: EndOfDay, lastReadingHour: 23, "max(usage * rate, 5)");

        before.VariableCost.Should().BeGreaterThan(21 * DayRate).And.Be(after.VariableCost);
    }

    private static readonly string SilenceWarning =
        $"Meter 'Plug': {UsageQualityFlagDescriptions.Describe(UsageQualityFlag.MissingSamples)}";

    private TariffEvaluationResult EvaluateToday(
        TariffMode mode,
        MeasurementKind kind,
        DateTimeOffset now,
        int lastReadingHour,
        string expression = "usage * rate")
    {
        clock.SetUtcNow(now);
        var meter = new UtilityMeter(Guid.NewGuid(), "Plug", UtilityType.Electricity, Guid.NewGuid(), "Energy",
            kind == MeasurementKind.InstantaneousPower ? "W" : "kWh", kind, null, null, true, null, Midnight);
        var readings = HourlyReadings(kind, lastReadingHour);
        var use = new Dictionary<Guid, MeterUse>
        {
            [meter.Id] = Profiles.Read(kind, meter.Unit, Midnight, EndOfDay, readings[^1].At, readings)
        };
        var service = new TariffEvaluationService(new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default,
            clock, NullLogger<TariffEvaluationService>.Instance);

        return service.Evaluate(NightRatePlan(mode, expression), Midnight, EndOfDay, [meter], use);
    }

    private static List<(DateTimeOffset At, double Value)> HourlyReadings(MeasurementKind kind, int lastHour) => kind switch
    {
        MeasurementKind.CumulativeCounter => [.. Enumerable.Range(0, lastHour + 1).Select(hour => (Midnight.AddHours(hour), 100.0 + hour))],
        MeasurementKind.DeltaUsage => [.. Enumerable.Range(1, lastHour).Select(hour => (Midnight.AddHours(hour), 1.0))],
        _ => [.. Enumerable.Range(0, lastHour + 1).Select(hour => (Midnight.AddHours(hour), 1000.0))]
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
