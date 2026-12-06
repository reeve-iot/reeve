using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;
using DomainEntities = Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class UtilityPreviewServiceTests : IDisposable
{
    private readonly ReeveDbContext _dbContext;
    private readonly ITariffEvaluationService _tariffEvaluationService = Substitute.For<ITariffEvaluationService>();
    private readonly IConsumptionCalculationService _consumptionService = Substitute.For<IConsumptionCalculationService>();
    private readonly IFormulaEngine _formulaEngine = Substitute.For<IFormulaEngine>();
    private readonly UtilityPreviewService _service;

    public UtilityPreviewServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _dbContext = new ReeveDbContext(options);
        _service = new UtilityPreviewService(_dbContext, _tariffEvaluationService, _consumptionService, _formulaEngine, new PermissiveUtilityDeviceAccessFilter(_dbContext));
    }

    public void Dispose() => _dbContext.Dispose();

    private static DomainEntities.TariffPlan MakePlan(Guid id) =>
        new(id, "Plan", DomainEntities.UtilityType.Electricity, "EUR", null, null, 1,
            DomainEntities.TariffMode.SimpleComponents, DateTimeOffset.UtcNow);

    private static DomainEntities.UtilityMeter MakeMeter(Guid id, Guid? parentId = null) =>
        new(id, "Meter", DomainEntities.UtilityType.Electricity, Guid.NewGuid(), "energy", "kWh",
            DomainEntities.MeasurementKind.CumulativeCounter, null, parentId, true, null, DateTimeOffset.UtcNow);

    public static TheoryData<double> RefusedRangeHours => [0, -1, UtilityRequestRange.MaxSpan.TotalHours + 1];

    [Theory]
    [MemberData(nameof(RefusedRangeHours))]
    public async Task HistoricalPreviewAsync_EmptyReversedOrOverlongRange_IsRefused(double hours)
    {
        var plan = MakePlan(Guid.NewGuid());
        _dbContext.TariffPlans.Add(plan);
        _dbContext.UtilityMeters.Add(MakeMeter(Guid.NewGuid()));
        await _dbContext.SaveChangesAsync();
        var from = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var request = new HistoricalSensorPreviewRequest(null, null, null, true, from, from.AddHours(hours), plan.Id);

        var action = async () => await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        await action.Should().ThrowAsync<ArgumentException>();
        await _consumptionService.DidNotReceiveWithAnyArgs().CalculateAsync(default!, default, default, default);
    }

    [Fact]
    public async Task HistoricalPreviewAsync_WholeHomeTrue_ReportsCoverage100()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid());
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(300, 300, "kWh", [UsageQualityFlag.Ok]));
        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(100, 20, 120, []));

        var request = new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.DataQuality.CoveragePercentage.Should().Be(100,
            "whole-home scope covers 100% of home usage");
    }

    [Fact]
    public async Task HistoricalPreviewAsync_NoMeterOfThePlansUtilityCounted_SaysSoAndClaimsNoUnit()
    {
        var planId = Guid.NewGuid();
        var plan = new DomainEntities.TariffPlan(planId, "Water", DomainEntities.UtilityType.Water, "EUR", null, null, 1,
            DomainEntities.TariffMode.SimpleComponents, DateTimeOffset.UtcNow);
        _dbContext.TariffPlans.Add(plan);
        _dbContext.UtilityMeters.Add(MakeMeter(Guid.NewGuid()));
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;
        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(0, 12, 12, []));

        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId));

        result.Unit.Should().BeNull("no water meter was counted, so no unit is known");
        result.DataQuality.Warnings.Should().ContainSingle(w => w.Contains("No water meter"));
        result.EstimatedCost.Should().Be(12);
    }

    [Fact]
    public async Task HistoricalPreviewAsync_ChildMeterSelected_ReportsCoverageZero()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var childMeter = MakeMeter(Guid.NewGuid(), parentId: Guid.NewGuid());
        _dbContext.UtilityMeters.Add(childMeter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(childMeter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(100, 100, "kWh", [UsageQualityFlag.Ok]));
        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(50, 0, 50, []));

        var request = new HistoricalSensorPreviewRequest(childMeter.Id, null, null, false, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.DataQuality.CoveragePercentage.Should().Be(0,
            "a child (submeter) is partial scope and must not claim 100% coverage");
    }

    [Fact]
    public async Task HistoricalPreviewAsync_RootMeterSelectedByMeterId_ReportsCoverage100()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var rootMeter = MakeMeter(Guid.NewGuid(), parentId: null);
        _dbContext.UtilityMeters.Add(rootMeter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(rootMeter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(300, 300, "kWh", [UsageQualityFlag.Ok]));
        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(200, 25, 225, []));

        var request = new HistoricalSensorPreviewRequest(rootMeter.Id, null, null, false, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.DataQuality.CoveragePercentage.Should().Be(100,
            "selecting the root (whole-home) meter by MeterId should report 100% coverage");
    }

    [Fact]
    public async Task ManualPreviewAsync_DivisionByZero_ReturnsFiniteErrorResponse()
    {
        var service = new UtilityPreviewService(
            _dbContext, _tariffEvaluationService, _consumptionService, new FormulaEngine(),
            new PermissiveUtilityDeviceAccessFilter(_dbContext));

        var request = new ManualFormulaPreviewRequest(
            VariableCostExpression: "1 / 0",
            FixedCostExpression: "0",
            VariableValues: new Dictionary<string, double>(),
            ScheduledValues: new Dictionary<string, IReadOnlyCollection<ManualBucketValue>>());

        var result = await service.ManualPreviewAsync(Guid.NewGuid(), request);

        result.ErrorMessage.Should().NotBeNullOrEmpty("a non-finite result must be reported as a formula error");
        double.IsFinite(result.VariableCost).Should().BeTrue("the response must carry a JSON-serializable (finite) cost");
        double.IsFinite(result.FixedCost).Should().BeTrue();
        double.IsFinite(result.TotalCost).Should().BeTrue();
    }

    [Fact]
    public async Task ManualPreviewAsync_InfinityResult_ReturnsFiniteErrorResponse()
    {
        _formulaEngine
            .Evaluate(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, double>>())
            .Returns(double.PositiveInfinity);

        var request = new ManualFormulaPreviewRequest(
            VariableCostExpression: "huge * huge",
            FixedCostExpression: "0",
            VariableValues: new Dictionary<string, double>(),
            ScheduledValues: new Dictionary<string, IReadOnlyCollection<ManualBucketValue>>());

        var result = await _service.ManualPreviewAsync(Guid.NewGuid(), request);

        result.ErrorMessage.Should().NotBeNullOrEmpty();
        double.IsFinite(result.TotalCost).Should().BeTrue("Infinity must never reach the JSON serializer");
    }

    [Fact]
    public async Task ManualPreviewAsync_FiniteResult_ReturnsComputedCostsWithNoError()
    {
        var service = new UtilityPreviewService(
            _dbContext, _tariffEvaluationService, _consumptionService, new FormulaEngine(),
            new PermissiveUtilityDeviceAccessFilter(_dbContext));

        var request = new ManualFormulaPreviewRequest(
            VariableCostExpression: "usage * 2",
            FixedCostExpression: "5",
            VariableValues: new Dictionary<string, double> { ["usage"] = 10 },
            ScheduledValues: new Dictionary<string, IReadOnlyCollection<ManualBucketValue>>());

        var result = await service.ManualPreviewAsync(Guid.NewGuid(), request);

        result.ErrorMessage.Should().BeNull();
        result.VariableCost.Should().Be(20);
        result.FixedCost.Should().Be(5);
        result.TotalCost.Should().Be(25);
    }

    [Fact]
    public async Task HistoricalPreviewAsync_TariffProducesNanTotalCost_ReturnsCostZeroWithWarning()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid());
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(300, 300, "kWh", [UsageQualityFlag.Ok]));

        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(double.NaN, double.NaN, double.NaN, []));

        var request = new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        double.IsFinite(result.EstimatedCost).Should().BeTrue(
            "NaN/Infinity must never reach the JSON serializer; the response must carry a finite cost");
        result.EstimatedCost.Should().Be(0, "non-finite cost must be coerced to 0");
        result.DataQuality.Warnings.Should().Contain(w => w.Contains("non-finite"),
            "a warning must explain the cost was zeroed due to a formula error");
    }

    [Fact]
    public async Task HistoricalPreviewAsync_TariffProducesPositiveInfinity_ReturnsCostZeroWithWarning()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid());
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(50, 50, "kWh", [UsageQualityFlag.Ok]));

        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(double.PositiveInfinity, 0, double.PositiveInfinity, []));

        var request = new HistoricalSensorPreviewRequest(meter.Id, null, null, false, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        double.IsFinite(result.EstimatedCost).Should().BeTrue("Infinity must be coerced before it reaches the serializer");
        result.EstimatedCost.Should().Be(0);
        result.DataQuality.Warnings.Should().Contain(w => w.Contains("non-finite"));
    }

    [Fact]
    public async Task HistoricalPreviewAsync_NoMeters_ReportsCoverageZero()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(0, 0, 0, []));

        var request = new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.DataQuality.CoveragePercentage.Should().Be(0);
    }

    [Fact]
    public async Task HistoricalPreviewAsync_UnsupportedUnit_WarnsThatUsageIsNotConverted()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid());
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(18320, 18320, "bananas", [UsageQualityFlag.UnsupportedConversion]));
        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(0, 0, 0, []));

        var request = new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.DataQuality.Warnings.Should().Contain(w => w.Contains("convert", StringComparison.OrdinalIgnoreCase),
            "an unconvertible unit must not be reported as a clean result");
    }

    [Fact]
    public async Task HistoricalPreviewAsync_CounterReset_SurfacesTheFlagAsProse()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid());
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(10, 10, "kWh", [UsageQualityFlag.CounterResetDetected]));
        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(0, 0, 0, []));

        var request = new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.DataQuality.Warnings.Should().NotContain(w => w == nameof(UsageQualityFlag.CounterResetDetected));
        result.DataQuality.Warnings.Should().Contain(w => w.Contains("reset", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HistoricalPreviewAsync_CleanUsage_AddsNoUsageWarning()
    {
        var planId = Guid.NewGuid();
        var plan = MakePlan(planId);
        _dbContext.TariffPlans.Add(plan);

        var meter = MakeMeter(Guid.NewGuid());
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var from = DateTimeOffset.UtcNow.AddDays(-7);
        var to = DateTimeOffset.UtcNow;

        _consumptionService
            .CalculateAsync(meter, from, to, Arg.Any<CancellationToken>())
            .Returns(new UsageResult(300, 300, "kWh", [UsageQualityFlag.Ok]));
        _tariffEvaluationService
            .EvaluateAsync(plan, from, to, Arg.Any<IReadOnlyCollection<DomainEntities.UtilityMeter>>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>?>(), Arg.Any<IReadOnlySet<Guid>?>())
            .Returns(new TariffEvaluationResult(0, 0, 0, []));

        var request = new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId);
        var result = await _service.HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.DataQuality.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void UsageQualityFlagDescriptions_DescribesEveryFlagWithoutLeakingTheEnumName()
    {
        foreach (var flag in Enum.GetValues<UsageQualityFlag>())
        {
            var message = UsageQualityFlagDescriptions.Describe(flag);

            if (flag == UsageQualityFlag.Ok)
            {
                message.Should().BeEmpty("a clean result has nothing to report");
                continue;
            }

            message.Should().NotBe(flag.ToString(), "the enum name is not a sentence a user can act on");
            message.Should().EndWith(".");
        }
    }
}
