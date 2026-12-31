using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;
using DomainEntities = Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class UtilityAggregationServiceTests : IDisposable
{
    private readonly ReeveDbContext _dbContext;
    private readonly IConsumptionCalculationService _consumptionService = Substitute.For<IConsumptionCalculationService>();
    private readonly ITariffEvaluationService _tariffService = Substitute.For<ITariffEvaluationService>();
    private readonly UtilityAggregationService _service;

    public UtilityAggregationServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _dbContext = new ReeveDbContext(options);
        _service = new UtilityAggregationService(_dbContext, _consumptionService, _tariffService, new PermissiveUtilityDeviceAccessFilter(_dbContext), HomeConfigs.Default);
    }

    public void Dispose() => _dbContext.Dispose();

    private static DomainEntities.UtilityMeter MakeMeter(Guid id, string name, Guid? parentId = null, bool marked = false) =>
        new(id, name, DomainEntities.UtilityType.Electricity, Guid.NewGuid(), "energy", "kWh",
            DomainEntities.MeasurementKind.CumulativeCounter, null, parentId, true, null, DateTimeOffset.UtcNow, marked);

    private static UtilityAggregationRequest MakeRequest(DateTimeOffset from, DateTimeOffset to, IReadOnlyCollection<Guid>? meterIds = null, bool includeFixedCosts = false, Guid? tariffPlanId = null) =>
        new(["Electricity"], meterIds, null, null, tariffPlanId, from, to, "", UtilityGroupBy.Meter, includeFixedCosts);

    private void StubTotalOfAnyMeter(DateTimeOffset from, DateTimeOffset to, UsageResult usage)
    {
        _consumptionService.GetSamplesAsync(Arg.Any<DomainEntities.UtilityMeter>(), from, to, Arg.Any<CancellationToken>()).Returns(new List<SamplePoint>());
        _consumptionService.Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), Arg.Any<DomainEntities.MeasurementKind>(), Arg.Any<string>()).Returns(usage);
    }

    private static DomainEntities.TariffPlan MakeTariffPlan(Guid id, DomainEntities.UtilityType utilityType = DomainEntities.UtilityType.Electricity) =>
        new(id, "Test Plan", utilityType, "EUR", null, null, 1, DomainEntities.TariffMode.SimpleComponents, DateTimeOffset.UtcNow);

    [Fact]
    public async Task GetAggregationAsync_MultipleMeters_ProcessesAllMetersSequentially()
    {
        var meter1 = MakeMeter(Guid.NewGuid(), "Meter1");
        var meter2 = MakeMeter(Guid.NewGuid(), "Meter2");
        _dbContext.UtilityMeters.AddRange(meter1, meter2);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(meter1, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));
        _consumptionService
            .CalculateAsync(meter2, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(200, 200, "kWh", [UsageQualityFlag.Ok]));

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        await _consumptionService.Received(1).CalculateAsync(meter1, from, to, Arg.Any<CancellationToken>());
        await _consumptionService.Received(1).CalculateAsync(meter2, from, to, Arg.Any<CancellationToken>());
        result.Rows.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(25)]
    [InlineData(-25)]
    public async Task GetAggregationAsync_WithTariffAndMultipleMeters_FixedCostOrCreditAppliedOnceAcrossTheRowsAndTheHeadline(double fixedCost)
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter1 = MakeMeter(Guid.NewGuid(), "Meter1");
        var meter2 = MakeMeter(Guid.NewGuid(), "Meter2");
        _dbContext.UtilityMeters.AddRange(meter1, meter2);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        StubTotalOfAnyMeter(from, to, new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(85, 0, 85, []));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), fixedCostOnly: true, ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(0, fixedCost, fixedCost, []));

        var request = MakeRequest(from, to, includeFixedCosts: true, tariffPlanId: planId);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Rows.Sum(r => r.EstimatedFixedCost).Should().Be(fixedCost, "fixed cost must appear once regardless of meter count");
        result.Rows.Should().NotBeEmpty().And.OnlyContain(r => r.EstimatedTotalCost == 85 + fixedCost / 2);
        result.EstimatedTotalCost.Should().Be(85 + fixedCost);
    }

    [Fact]
    public async Task GetAggregationAsync_GroupByUtilityType_FixedCostAppliedToMatchingGroup()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId, DomainEntities.UtilityType.Electricity);
        _dbContext.TariffPlans.Add(plan);

        var meter1 = MakeMeter(Guid.NewGuid(), "ElecMeter1");
        var meter2 = MakeMeter(Guid.NewGuid(), "ElecMeter2");
        _dbContext.UtilityMeters.AddRange(meter1, meter2);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        StubTotalOfAnyMeter(from, to, new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(85, 0, 85, []));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), fixedCostOnly: true, ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(0, 25, 25, []));

        var request = new UtilityAggregationRequest(
            ["Electricity"], null, null, null, planId, from, to, "", UtilityGroupBy.UtilityType, true);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        var elecGroup = result.Rows.Single(r => r.UtilityType == "Electricity");
        elecGroup.EstimatedFixedCost.Should().Be(25, "fixed cost must be applied exactly once to the matching utility-type group");
        result.Rows.Sum(r => r.EstimatedFixedCost).Should().Be(25);
    }

    [Fact]
    public void SplitIntoBuckets_BillingPeriodGranularity_NoPlan_FallsBackToMonth()
    {
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, to, UtilityGranularity.BillingPeriod, TimeZoneInfo.Utc, null);

        buckets.Should().HaveCount(2);
        buckets[0].From.Should().Be(from);
        buckets[0].To.Should().Be(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        buckets[1].From.Should().Be(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        buckets[1].To.Should().Be(to);
    }

    [Fact]
    public void SplitIntoBuckets_BillingPeriodGranularity_WithPlan_UsesBillingPeriodStartDay()
    {
        var plan = new DomainEntities.TariffPlan(Guid.NewGuid(), "Plan", DomainEntities.UtilityType.Electricity, "PLN",
            null, null, 15, DomainEntities.TariffMode.SimpleComponents, DateTimeOffset.UtcNow);

        var from = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 3, 15, 0, 0, 0, TimeSpan.Zero);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, to, UtilityGranularity.BillingPeriod, TimeZoneInfo.Utc, plan);

        buckets.Should().HaveCount(2);
        buckets[0].From.Should().Be(from);
        buckets[0].To.Should().Be(new DateTimeOffset(2026, 2, 15, 0, 0, 0, TimeSpan.Zero));
        buckets[1].From.Should().Be(new DateTimeOffset(2026, 2, 15, 0, 0, 0, TimeSpan.Zero));
        buckets[1].To.Should().Be(to);
    }

    [Fact]
    public void SplitIntoBuckets_BillingPeriodGranularity_StartDay20_ProducesCorrectBuckets()
    {
        var plan = new DomainEntities.TariffPlan(Guid.NewGuid(), "Plan", DomainEntities.UtilityType.Gas, "EUR",
            null, null, 20, DomainEntities.TariffMode.SimpleComponents, DateTimeOffset.UtcNow);

        var from = new DateTimeOffset(2026, 3, 20, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 5, 20, 0, 0, 0, TimeSpan.Zero);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, to, UtilityGranularity.BillingPeriod, TimeZoneInfo.Utc, plan);

        buckets.Should().HaveCount(2);
        buckets[0].From.Should().Be(from);
        buckets[0].To.Should().Be(new DateTimeOffset(2026, 4, 20, 0, 0, 0, TimeSpan.Zero));
        buckets[1].To.Should().Be(to);
    }

    [Theory]
    [InlineData(UtilityGranularity.Day, "2026-03-27T23:00:00Z", "2026-03-31T22:00:00Z", 4)]
    [InlineData(UtilityGranularity.Day, "2026-10-23T22:00:00Z", "2026-10-26T23:00:00Z", 3)]
    [InlineData(UtilityGranularity.Week, "2026-03-22T23:00:00Z", "2026-04-05T22:00:00Z", 2)]
    [InlineData(UtilityGranularity.Month, "2025-12-31T23:00:00Z", "2026-12-31T23:00:00Z", 12)]
    public void SplitIntoBuckets_CalendarGranularity_StartsEveryBucketAtHomeMidnightAcrossDaylightSaving(
        string granularity, string fromStr, string toStr, int expectedBuckets)
    {
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

        var buckets = UtilityAggregationService.SplitIntoBuckets(
            DateTimeOffset.Parse(fromStr), DateTimeOffset.Parse(toStr), granularity, warsaw);

        buckets.Should().HaveCount(expectedBuckets);
        buckets.Should().NotBeEmpty().And.OnlyContain(b => TimeZoneInfo.ConvertTime(b.From, warsaw).TimeOfDay == TimeSpan.Zero
            && TimeZoneInfo.ConvertTime(b.To, warsaw).TimeOfDay == TimeSpan.Zero);
    }

    [Theory]
    [InlineData("Europe/Warsaw", "2026-03-27T01:30:00Z", "02:30,02:30,03:30,02:30")]
    [InlineData("America/Santiago", "2026-09-04T04:00:00Z", "00:00,00:00,01:00,00:00,00:00")]
    public void SplitIntoBuckets_DayGranularity_ReturnsToTheAnchorTimeAfterADaylightSavingGap(
        string zoneId, string fromStr, string expectedLocalStarts)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var expected = expectedLocalStarts.Split(',');
        var from = DateTimeOffset.Parse(fromStr);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, from.AddDays(expected.Length), UtilityGranularity.Day, zone);

        buckets.Take(expected.Length).Select(b => TimeZoneInfo.ConvertTime(b.From, zone).ToString("HH:mm"))
            .Should().Equal(expected);
    }

    [Fact]
    public void SplitIntoBuckets_MonthGranularity_KeepsTheAnchorDayAfterAShortMonth()
    {
        var from = new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, to, UtilityGranularity.Month, TimeZoneInfo.Utc);

        buckets.Select(b => b.From.Day).Should().Equal(31, 28, 31, 30, 31);
    }

    [Fact]
    public void SplitIntoBuckets_DayGranularity_TheAutumnChangeDayIsTwentyFiveHoursLong()
    {
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        var from = new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, from.AddHours(49), UtilityGranularity.Day, warsaw);

        buckets.Select(b => b.To - b.From).Should().Equal(TimeSpan.FromHours(25), TimeSpan.FromHours(24));
    }

    [Fact]
    public void SplitIntoBuckets_BillingPeriodGranularity_CutsPeriodsAtHomeMidnight()
    {
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        var plan = new DomainEntities.TariffPlan(Guid.NewGuid(), "Plan", DomainEntities.UtilityType.Electricity, "PLN",
            null, null, 10, DomainEntities.TariffMode.SimpleComponents, DateTimeOffset.UtcNow);
        var from = new DateTimeOffset(2026, 3, 9, 23, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 5, 9, 22, 0, 0, TimeSpan.Zero);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, to, UtilityGranularity.BillingPeriod, warsaw, plan);

        buckets.Select(b => b.From).Should().Equal(from, new DateTimeOffset(2026, 4, 9, 22, 0, 0, TimeSpan.Zero));
        buckets[^1].To.Should().Be(to);
    }

    [Fact]
    public void SplitIntoBuckets_MonthGranularity_IgnoresPlan()
    {
        var plan = new DomainEntities.TariffPlan(Guid.NewGuid(), "Plan", DomainEntities.UtilityType.Electricity, "PLN",
            null, null, 15, DomainEntities.TariffMode.SimpleComponents, DateTimeOffset.UtcNow);

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

        var buckets = UtilityAggregationService.SplitIntoBuckets(from, to, UtilityGranularity.Month, TimeZoneInfo.Utc, plan);

        buckets.Should().HaveCount(2);
        buckets[0].From.Should().Be(from);
        buckets[0].To.Should().Be(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task GetAggregationAsync_FromAfterTo_ThrowsArgumentException()
    {
        var now = new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);
        var request = MakeRequest(now, now.AddHours(-1));

        var action = async () => await _service.GetAggregationAsync(Guid.NewGuid(), request);

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task GetAggregationAsync_FromEqualsTo_ThrowsArgumentException()
    {
        var now = new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);
        var request = MakeRequest(now, now);

        var action = async () => await _service.GetAggregationAsync(Guid.NewGuid(), request);

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task GetAggregationAsync_UnboundedHourRange_ThrowsArgumentExceptionInsteadOfExhaustingMemory()
    {
        var from = new DateTimeOffset(1, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero);
        var request = new UtilityAggregationRequest(
            ["Electricity"], null, null, null, null, from, to, UtilityGranularity.Hour, UtilityGroupBy.UtilityType, true);

        var action = async () => await _service.GetAggregationAsync(Guid.NewGuid(), request);

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(UtilityGranularity.Hour, 24)]
    [InlineData(UtilityGranularity.Day, 1)]
    [InlineData(UtilityGranularity.Week, 1)]
    public void EstimateBucketCount_FixedGranularity_CountsBucketsAcrossOneDay(string granularity, long expected)
    {
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);

        UtilityAggregationService.EstimateBucketCount(from, to, granularity).Should().Be(expected);
    }

    [Fact]
    public void EstimateBucketCount_EmptyGranularity_ReturnsZero()
    {
        var from = new DateTimeOffset(1, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);

        UtilityAggregationService.EstimateBucketCount(from, to, "").Should().Be(0);
    }

    [Fact]
    public void EstimateBucketCount_UnboundedHourRange_ExceedsCap()
    {
        var from = new DateTimeOffset(1, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero);

        UtilityAggregationService.EstimateBucketCount(from, to, UtilityGranularity.Hour)
            .Should().BeGreaterThan(100_000);
    }

    [Fact]
    public async Task GetAggregationAsync_RangeLongerThanTheCapWithoutGranularity_IsRefused()
    {
        var from = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var request = MakeRequest(from, from + UtilityRequestRange.MaxSpan + TimeSpan.FromHours(1));

        var action = async () => await _service.GetAggregationAsync(Guid.NewGuid(), request);

        await action.Should().ThrowAsync<ArgumentException>();
        await _consumptionService.DidNotReceiveWithAnyArgs().GetSamplesAsync(default!, default, default, default);
    }

    [Fact]
    public void ValidateRange_RangeAtTheCap_IsAccepted()
    {
        var from = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var request = new UtilityAggregationRequest(
            ["Electricity"], null, null, null, null, from, from + UtilityRequestRange.MaxSpan, UtilityGranularity.Day, UtilityGroupBy.UtilityType, false);

        var act = () => UtilityAggregationService.ValidateRange(request);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task GetAggregationAsync_CancelledWhileTimeSeriesRuns_StopsBeforeTheNextBucket()
    {
        var meter = MakeMeter(Guid.NewGuid(), "Meter");
        _dbContext.UtilityMeters.Add(meter);
        var plan = MakeTariffPlan(Guid.NewGuid());
        plan.AddVariable(new DomainEntities.TariffVariable(Guid.NewGuid(), plan.Id, "rate", DomainEntities.TariffVariableKind.ScheduledCoefficient, null, 1.0, null));
        _dbContext.TariffPlans.Add(plan);
        await _dbContext.SaveChangesAsync();

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        StubTotalOfAnyMeter(from, to, new UsageResult(1, 1, "kWh", [UsageQualityFlag.Ok]));

        using var cancellation = new CancellationTokenSource();
        var bucketEvaluations = 0;
        _tariffService
            .EvaluateAsync(plan, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (call.ArgAt<DateTimeOffset>(1) != from || call.ArgAt<DateTimeOffset>(2) != to)
                {
                    bucketEvaluations++;
                    cancellation.Cancel();
                }
                return new TariffEvaluationResult(1, 0, 1, []);
            });

        var request = new UtilityAggregationRequest(
            ["Electricity"], null, null, null, plan.Id, from, to, UtilityGranularity.Hour, UtilityGroupBy.Meter, false);

        var action = async () => await _service.GetAggregationAsync(Guid.NewGuid(), request, cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
        bucketEvaluations.Should().Be(1);
    }

    [Fact]
    public void ValidateRange_TypicalMonthAtHourGranularity_DoesNotThrow()
    {
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(31);
        var request = new UtilityAggregationRequest(
            ["Electricity"], null, null, null, null, from, to, UtilityGranularity.Hour, UtilityGroupBy.UtilityType, false);

        var act = () => UtilityAggregationService.ValidateRange(request);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task GetAggregationAsync_ChildMeterOnlyFiltered_ReturnsScopeSelectedDevices()
    {
        var mainMeter = MakeMeter(Guid.NewGuid(), "Main");
        var childMeter = MakeMeter(Guid.NewGuid(), "Child", parentId: mainMeter.Id);
        _dbContext.UtilityMeters.AddRange(mainMeter, childMeter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        var request = MakeRequest(from, to, [childMeter.Id]);

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Scope.ScopeKind.Should().Be(UtilityScopeKind.SelectedDevices);
    }

    [Fact]
    public async Task GetAggregationAsync_AllMetersIncluded_ReturnsScopeWholeHome()
    {
        var mainMeter = MakeMeter(Guid.NewGuid(), "Main", marked: true);
        var childMeter = MakeMeter(Guid.NewGuid(), "Child", parentId: mainMeter.Id);
        _dbContext.UtilityMeters.AddRange(mainMeter, childMeter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        result.Scope.ScopeKind.Should().Be(UtilityScopeKind.WholeHome);
    }

    [Fact]
    public async Task GetAggregationAsync_MainMeterUsedNothing_ClaimsNoCoverage()
    {
        var mainMeter = MakeMeter(Guid.NewGuid(), "Main", marked: true);
        var childMeter = MakeMeter(Guid.NewGuid(), "Child", parentId: mainMeter.Id);
        _dbContext.UtilityMeters.AddRange(mainMeter, childMeter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(0, 0, "kWh", [UsageQualityFlag.Ok]));

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        result.Scope.ScopeKind.Should().Be(UtilityScopeKind.WholeHome);
        result.Scope.CoveragePercentage.Should().BeNull("with no use on the main meter there is nothing for sub-meters to cover");
    }

    [Fact]
    public async Task GetAggregationAsync_NoMeters_ReturnsScopeSelectedDevices()
    {
        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        result.Scope.ScopeKind.Should().Be(UtilityScopeKind.SelectedDevices);
    }

    [Fact]
    public async Task GetAggregationAsync_TariffProducesNanVariableCost_RowCostIsZero()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        StubTotalOfAnyMeter(from, to, new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(double.NaN, 0, double.NaN, []));

        var request = MakeRequest(from, to, tariffPlanId: planId);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Rows.Should().NotBeEmpty();
        foreach (var row in result.Rows)
        {
            double.IsFinite(row.EstimatedVariableCost).Should().BeTrue(
                "NaN from a tariff formula must be coerced before it reaches the JSON serializer");
            double.IsFinite(row.EstimatedTotalCost).Should().BeTrue();
            row.EstimatedVariableCost.Should().Be(0);
        }
    }

    [Fact]
    public async Task GetAggregationAsync_TariffProducesInfinityFixedCost_PlanFixedCostIsZeroInRows()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        StubTotalOfAnyMeter(from, to, new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(10, 0, 10, []));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                fixedCostOnly: true, ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(0, double.PositiveInfinity, double.PositiveInfinity, []));

        var request = MakeRequest(from, to, includeFixedCosts: true, tariffPlanId: planId);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        foreach (var row in result.Rows)
        {
            double.IsFinite(row.EstimatedFixedCost).Should().BeTrue(
                "Infinity from a tariff formula must be coerced before it reaches the JSON serializer");
            double.IsFinite(row.EstimatedTotalCost).Should().BeTrue();
            row.EstimatedFixedCost.Should().Be(0, "non-finite fixed cost must be coerced to 0");
        }
    }

    [Fact]
    public async Task GetAggregationAsync_TimeSeriesWithNanBucketCost_TimeSeriesPointCostIsZero()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero);

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _consumptionService
            .GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new SamplePoint(from.AddMinutes(30), 10) });

        _consumptionService
            .Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(50, 50, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                variableCostOnly: true, ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(double.NaN, 0, double.NaN, []));

        var request = new UtilityAggregationRequest(["Electricity"], null, null, null, planId, from, to, "Hour", UtilityGroupBy.Meter, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.TimeSeries.Should().NotBeEmpty();
        foreach (var point in result.TimeSeries)
        {
            double.IsFinite(point.EstimatedCost).Should().BeTrue(
                "NaN propagated through a proportional bucket estimate must be coerced to 0");
            point.EstimatedCost.Should().Be(0);
        }
    }

    [Fact]
    public async Task GetAggregationAsync_TariffProducesNanCost_GroupByUtilityType_RowCostIsZero()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId, DomainEntities.UtilityType.Electricity);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Meter");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        StubTotalOfAnyMeter(from, to, new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(double.NaN, 0, double.NaN, []));

        var request = new UtilityAggregationRequest(
            ["Electricity"], null, null, null, planId, from, to, "", UtilityGroupBy.UtilityType, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Rows.Should().NotBeEmpty();
        foreach (var row in result.Rows)
        {
            double.IsFinite(row.EstimatedVariableCost).Should().BeTrue(
                "NaN from a tariff formula in UtilityType grouping must be coerced before serialization");
            row.EstimatedVariableCost.Should().Be(0);
        }
    }

    [Fact]
    public async Task GetAggregationAsync_TariffProducesNanCost_GroupByUtilityType_ChildRowCostIsZero()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId, DomainEntities.UtilityType.Electricity);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Meter");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        StubTotalOfAnyMeter(from, to, new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(double.NaN, 0, double.NaN, []));

        var request = new UtilityAggregationRequest(
            ["Electricity"], null, null, null, planId, from, to, "", UtilityGroupBy.UtilityType, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        var allRows = result.Rows.Concat(result.Rows.SelectMany(r => r.Children ?? []));
        foreach (var row in allRows)
        {
            double.IsFinite(row.EstimatedVariableCost).Should().BeTrue(
                "NaN from tariff formula must not reach child rows in UtilityType grouping");
        }
    }

    [Fact]
    public async Task GetAggregationAsync_TariffProducesFiniteCost_ReturnsCorrectCost()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        StubTotalOfAnyMeter(from, to, new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(42.5, 0, 42.5, []));

        var request = MakeRequest(from, to, tariffPlanId: planId);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Rows.Sum(r => r.EstimatedVariableCost).Should().Be(42.5,
            "a finite variable cost must not be altered by the non-finite guard");
    }

    [Fact]
    public async Task GetAggregationAsync_MixedUtilityTypes_ReturnsScopeMixedPartial()
    {
        var elecMeter = new DomainEntities.UtilityMeter(Guid.NewGuid(), "Electric", DomainEntities.UtilityType.Electricity,
            Guid.NewGuid(), "energy", "kWh", DomainEntities.MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);
        var gasMeter = new DomainEntities.UtilityMeter(Guid.NewGuid(), "Gas", DomainEntities.UtilityType.Gas,
            Guid.NewGuid(), "volume", "m3", DomainEntities.MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);
        _dbContext.UtilityMeters.AddRange(elecMeter, gasMeter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        var request = new UtilityAggregationRequest(
            [], null, null, null, null, from, to, "", UtilityGroupBy.Meter, false);

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Scope.ScopeKind.Should().Be(UtilityScopeKind.MixedPartial);
    }

    [Fact]
    public async Task GetAggregationAsync_BucketedCounter_TotalAndBucketsComeFromOneRead()
    {
        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero);
        var samples = new List<SamplePoint> { new(from.AddMinutes(30), 10), new(from.AddMinutes(90), 25) };

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>()).Returns(samples);
        _consumptionService
            .Calculate(Arg.Is<IReadOnlyList<SamplePoint>>(x => ReferenceEquals(x, samples)), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(15, 15, "kWh", [UsageQualityFlag.Ok]));

        var request = new UtilityAggregationRequest(["Electricity"], null, null, null, null, from, to, "Hour", UtilityGroupBy.Meter, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Rows.Single().Usage.Should().Be(15, "the total is calculated over the list that was read");
        await _consumptionService.Received(1).GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>());
        await _consumptionService.DidNotReceive().CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(DomainEntities.MeasurementKind.DeltaUsage, "kWh")]
    [InlineData(DomainEntities.MeasurementKind.InstantaneousPower, "W")]
    public async Task GetAggregationAsync_BucketedDeltaOrPowerMeter_TotalTariffAndBucketsComeFromOneRead(DomainEntities.MeasurementKind kind, string unit)
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);
        var meter = new DomainEntities.UtilityMeter(Guid.NewGuid(), "Main", DomainEntities.UtilityType.Electricity, Guid.NewGuid(),
            kind == DomainEntities.MeasurementKind.InstantaneousPower ? "power" : "energy", unit, kind, null, null, true, null, DateTimeOffset.UtcNow);
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero);
        var samples = new List<SamplePoint> { new(from.AddMinutes(30), 10), new(from.AddMinutes(90), 25) };

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>()).Returns(samples);
        _consumptionService
            .Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), kind, unit)
            .Returns(new UsageResult(1, 1, "kWh", [UsageQualityFlag.Ok]));
        _consumptionService
            .Calculate(Arg.Is<IReadOnlyList<SamplePoint>>(x => ReferenceEquals(x, samples)), kind, unit)
            .Returns(new UsageResult(15, 15, "kWh", [UsageQualityFlag.Ok]));
        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, preFetchedSamples: Arg.Is<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(d => ReferenceEquals(d[meter.Id], samples)),
                countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(30, 0, 30, []));

        var request = new UtilityAggregationRequest(["Electricity"], null, null, null, planId, from, to, "Hour", UtilityGroupBy.Meter, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Rows.Single().Usage.Should().Be(15, "the total is calculated over the list that was read");
        result.Rows.Single().EstimatedVariableCost.Should().Be(30, "the tariff took the samples that were read, not a read of its own");
        result.TimeSeries.Should().HaveCount(2);
        await _consumptionService.Received(1).GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>());
        await _consumptionService.DidNotReceive().CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAggregationAsync_NonBucketedMeterWithTariff_TotalAndTariffComeFromOneRead()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);
        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero);
        var samples = new List<SamplePoint> { new(from.AddMinutes(30), 10), new(from.AddMinutes(90), 25) };

        _consumptionService.GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>()).Returns(samples);
        _consumptionService
            .Calculate(Arg.Is<IReadOnlyList<SamplePoint>>(x => ReferenceEquals(x, samples)), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(15, 15, "kWh", [UsageQualityFlag.Ok]));
        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, preFetchedSamples: Arg.Is<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(d => ReferenceEquals(d[meter.Id], samples)),
                countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(30, 0, 30, []));

        var request = new UtilityAggregationRequest(["Electricity"], null, null, null, planId, from, to, null!, UtilityGroupBy.Meter, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.Rows.Single().Usage.Should().Be(15);
        result.Rows.Single().EstimatedVariableCost.Should().Be(30);
        await _consumptionService.Received(1).GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>());
        await _consumptionService.DidNotReceive().CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAggregationAsync_TimeSeriesWithScheduledCoefficients_UsesBucketEvaluation()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        var variables = (List<DomainEntities.TariffVariable>)typeof(DomainEntities.TariffPlan).GetField("variables", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(plan)!;
        variables.Add(new DomainEntities.TariffVariable(Guid.NewGuid(), planId, "rate", DomainEntities.TariffVariableKind.ScheduledCoefficient, "PLN", 1.0, null));
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero);

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _consumptionService
            .GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint> { new SamplePoint(from.AddMinutes(30), 10), new SamplePoint(from.AddMinutes(90), 20) });

        _consumptionService
            .Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(50, 50, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(10.0, 0, 10.0, []));

        var request = new UtilityAggregationRequest(["Electricity"], null, null, null, planId, from, to, "Hour", UtilityGroupBy.Meter, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.TimeSeries.Should().HaveCount(2);

        await _tariffService.Received(1).EvaluateAsync(plan, from, from.AddHours(1), Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, fixedCostOnly: false, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>());
        await _tariffService.Received(1).EvaluateAsync(plan, from.AddHours(1), to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, fixedCostOnly: false, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>());

        result.TimeSeries.ElementAt(0).EstimatedCost.Should().Be(10.0);
        result.TimeSeries.ElementAt(1).EstimatedCost.Should().Be(10.0);
    }

    [Fact]
    public async Task GetAggregationAsync_TimeSeriesWithoutScheduledCoefficients_UsesproportionalFallback()
    {
        var planId = Guid.NewGuid();
        var plan = MakeTariffPlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid(), "Main");
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero);

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _consumptionService
            .GetSamplesAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new List<SamplePoint>
            {
                new SamplePoint(from.AddMinutes(-30), 0), new SamplePoint(from.AddMinutes(30), 25), new SamplePoint(from.AddMinutes(90), 50),
            });

        _consumptionService
            .Calculate(Arg.Any<IReadOnlyList<SamplePoint>>(), meter.MeasurementKind, meter.Unit)
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));

        _tariffService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>())
            .Returns(new TariffEvaluationResult(200.0, 0, 200.0, []));

        var request = new UtilityAggregationRequest(["Electricity"], null, null, null, planId, from, to, "Hour", UtilityGroupBy.Meter, false);
        var result = await _service.GetAggregationAsync(Guid.NewGuid(), request);

        result.TimeSeries.Should().HaveCount(2);

        await _tariffService.Received(1).EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>());
        await _tariffService.DidNotReceive().EvaluateAsync(plan, from, from.AddHours(1), Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(), variableCostOnly: true, fixedCostOnly: false, preFetchedSamples: Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>>(), countedMeterIds: Arg.Any<IReadOnlySet<Guid>>(), ct: Arg.Any<CancellationToken>());

        result.TimeSeries.ElementAt(0).EstimatedCost.Should().Be(50.0);
        result.TimeSeries.ElementAt(1).EstimatedCost.Should().Be(50.0);
    }

    [Fact]
    public async Task GetAggregationAsync_FlatSiblingMeters_ClaimsNoCoverage()
    {
        var a = MakeMeter(Guid.NewGuid(), "Balkon");
        var b = MakeMeter(Guid.NewGuid(), "Serwer");
        var c = MakeMeter(Guid.NewGuid(), "Pralka");
        _dbContext.UtilityMeters.AddRange(a, b, c);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;
        _consumptionService
            .CalculateAsync(Arg.Any<DomainEntities.UtilityMeter>(), from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(10, 10, "kWh", [UsageQualityFlag.Ok]));

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        result.Scope.CoveragePercentage.Should().BeNull("no meter is submetered, so coverage is not a fact about this home");
        result.Scope.ScopeKind.Should().Be(UtilityScopeKind.SelectedDevices);
    }

    [Theory]
    [InlineData(true, true, 2, 6)]
    [InlineData(false, true, 2, 2)]
    [InlineData(true, false, 2, 2)]
    public async Task GetAggregationAsync_ThreeLevels_CoversTheMetersDirectlyBehindTheMainOne(
        bool middleReads, bool middleIncluded, double plugUsage, double covered)
    {
        var main = MakeMeter(Guid.NewGuid(), "Main", marked: true);
        var middle = new DomainEntities.UtilityMeter(Guid.NewGuid(), "Middle", DomainEntities.UtilityType.Electricity, Guid.NewGuid(), "energy", "kWh",
            DomainEntities.MeasurementKind.CumulativeCounter, null, main.Id, middleIncluded, null, DateTimeOffset.UtcNow);
        var plug = MakeMeter(Guid.NewGuid(), "Plug", parentId: middle.Id);
        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;
        await StubUsagesAsync(from, to, (main, Read(10)), (middle, middleReads ? Read(6) : Silent), (plug, Read(plugUsage)));

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        result.Scope.SumOfChildrenUsage.Should().Be(covered);
        result.Scope.UnassignedUsage.Should().Be(10 - covered);
        result.Scope.CoveragePercentage.Should().BeApproximately(covered * 10, 0.0001);
    }

    [Fact]
    public async Task GetAggregationAsync_TwoSilentLevels_CoversTheFirstMetersBehindThemThatRead()
    {
        var main = MakeMeter(Guid.NewGuid(), "Main", marked: true);
        var upper = MakeMeter(Guid.NewGuid(), "Upper", parentId: main.Id);
        var lower = MakeMeter(Guid.NewGuid(), "Lower", parentId: upper.Id);
        var plug = MakeMeter(Guid.NewGuid(), "Plug", parentId: lower.Id);
        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;
        await StubUsagesAsync(from, to, (main, Read(10)), (upper, Silent), (lower, Silent), (plug, Read(3)));

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        result.Scope.SumOfChildrenUsage.Should().Be(3);
    }

    [Fact]
    public async Task GetAggregationAsync_SubMeterThatMeasuredNothing_IsNotReplacedByTheMetersBehindIt()
    {
        var main = MakeMeter(Guid.NewGuid(), "Main", marked: true);
        var middle = MakeMeter(Guid.NewGuid(), "Middle", parentId: main.Id);
        var plug = MakeMeter(Guid.NewGuid(), "Plug", parentId: middle.Id);
        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;
        await StubUsagesAsync(from, to, (main, Read(10)), (middle, Read(0)), (plug, Read(2)));

        var result = await _service.GetAggregationAsync(Guid.NewGuid(), MakeRequest(from, to));

        result.Scope.SumOfChildrenUsage.Should().Be(0);
    }

    private static UsageResult Read(double kilowattHours) => new(kilowattHours, kilowattHours, "kWh", [UsageQualityFlag.Ok]);

    private static UsageResult Silent => new(0, 0, "kWh", [UsageQualityFlag.MissingSamples]) { Measured = false };

    private async Task StubUsagesAsync(DateTimeOffset from, DateTimeOffset to, params (DomainEntities.UtilityMeter Meter, UsageResult Usage)[] meters)
    {
        _dbContext.UtilityMeters.AddRange(meters.Select(m => m.Meter));
        await _dbContext.SaveChangesAsync();
        foreach (var (meter, usage) in meters)
        {
            _consumptionService.CalculateAsync(meter, from, to, Arg.Any<CancellationToken>()).Returns(usage);
        }
    }
}
