using Microsoft.EntityFrameworkCore;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;
using AwesomeAssertions;
using NSubstitute;
using System.Text.Json;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class TariffServiceTests : IDisposable
{
    private readonly ReeveDbContext _dbContext;
    private readonly TestClock _clock;
    private readonly IFormulaEngine _formulaEngine = Substitute.For<IFormulaEngine>();
    private readonly TariffService _service;
    private readonly Guid _userId = Guid.NewGuid();

    public TariffServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _dbContext = new ReeveDbContext(options);
        _clock = new TestClock(DateTimeOffset.UtcNow);
        _service = new TariffService(_dbContext, _formulaEngine, _clock);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    [Fact]
    public async Task CreatePlanAsync_ValidRequest_CreatesPlan()
    {
        var request = new CreateTariffPlanRequest(
            "Flat Rate",
            "Electricity",
            "PLN",
            null,
            null,
            1,
            "SimpleComponents");

        var result = await _service.CreatePlanAsync(_userId, request);

        result.Name.Should().Be("Flat Rate");
        result.UtilityType.Should().Be("Electricity");
        result.Mode.Should().Be("SimpleComponents");
        result.BillingPeriodStartDay.Should().Be(1);

        var plan = await _dbContext.TariffPlans.FirstOrDefaultAsync(p => p.Id == result.Id);
        plan.Should().NotBeNull();
    }

    [Fact]
    public async Task DuplicatePlanAsync_DeepClonesEverything()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Original", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, Domain.Entities.TariffMode.SimpleComponents, _clock.UtcNow);
        _dbContext.TariffPlans.Add(plan);

        var variable = new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.Constant, "PLN/kWh", 0.85, null);
        _dbContext.TariffVariables.Add(variable);

        var rule = new ScheduledCoefficientRule(Guid.NewGuid(), variable.Id, 0, 127, new TimeOnly(0, 0), new TimeOnly(23, 59), 0.85, null, null);
        _dbContext.ScheduledCoefficientRules.Add(rule);

        var component = new TariffComponent(Guid.NewGuid(), plan.Id, "Energy", TariffComponentType.PerUsage, "usage", "rate", null, "kWh");
        _dbContext.TariffComponents.Add(component);

        await _dbContext.SaveChangesAsync();

        var result = await _service.DuplicatePlanAsync(_userId, plan.Id);

        result.Name.Should().Be("Original (Copy)");
        result.Id.Should().NotBe(plan.Id);
        result.BillingPeriodStartDay.Should().Be(1);

        var newVariables = await _dbContext.TariffVariables.Where(v => v.TariffPlanId == result.Id).ToListAsync();
        newVariables.Should().HaveCount(1);
        newVariables[0].Name.Should().Be("rate");

        var newRules = await _dbContext.ScheduledCoefficientRules.Where(r => r.TariffVariableId == newVariables[0].Id).ToListAsync();
        newRules.Should().HaveCount(1);
        newRules[0].DaysOfWeek.Should().Be(127);

        var newComponents = await _dbContext.TariffComponents.Where(c => c.TariffPlanId == result.Id).ToListAsync();
        newComponents.Should().HaveCount(1);
    }

    [Fact]
    public async Task UpsertFormulaAsync_CreatesOrUpdatesFormula()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, Domain.Entities.TariffMode.AdvancedFormula, _clock.UtcNow);
        _dbContext.TariffPlans.Add(plan);
        await _dbContext.SaveChangesAsync();

        var request = new UpsertTariffFormulaRequest("usage * 0.85", "15.0");

        _formulaEngine.Parse(Arg.Any<string>())
            .Returns(new FormulaParseResult(true, [], new HashSet<string> { "usage" }));

        var result = await _service.UpsertFormulaAsync(_userId, plan.Id, request);

        result.VariableCostExpression.Should().Be("usage * 0.85");
        result.FixedCostExpression.Should().Be("15.0");

        var formula = await _dbContext.TariffFormulas.FirstOrDefaultAsync(f => f.TariffPlanId == plan.Id);
        formula.Should().NotBeNull();
        formula!.VariableCostExpression.Should().Be("usage * 0.85");
    }

    [Fact]
    public async Task UpsertFormulaAsync_InvalidExpression_ThrowsAndPersistsNothing()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Plan", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, Domain.Entities.TariffMode.AdvancedFormula, _clock.UtcNow);
        _dbContext.TariffPlans.Add(plan);
        await _dbContext.SaveChangesAsync();

        _formulaEngine.Parse("usage +")
            .Returns(new FormulaParseResult(false, ["Unexpected token '' at position 2."], new HashSet<string>()));
        _formulaEngine.Parse("0")
            .Returns(new FormulaParseResult(true, [], new HashSet<string>()));

        var request = new UpsertTariffFormulaRequest("usage +", "0");

        var act = async () => await _service.UpsertFormulaAsync(_userId, plan.Id, request);

        await act.Should().ThrowAsync<FormulaValidationException>();
        (await _dbContext.TariffFormulas.AnyAsync(f => f.TariffPlanId == plan.Id))
            .Should().BeFalse(because: "a rejected formula must not be persisted");
    }

    [Fact]
    public async Task CreatePlanAsync_NonIsoCurrency_ThrowsArgumentException()
    {
        var request = new CreateTariffPlanRequest(
            "Bad Currency", "Electricity", "NOT-A-CURRENCY", null, null, 1, "SimpleComponents");

        var act = async () => await _service.CreatePlanAsync(_userId, request);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task CreatePlanAsync_ValidFromOnOrAfterValidTo_ThrowsArgumentException()
    {
        var from = new DateTimeOffset(2026, 6, 2, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var request = new CreateTariffPlanRequest(
            "Bad Window", "Electricity", "PLN", from, to, 1, "SimpleComponents");

        var act = async () => await _service.CreatePlanAsync(_userId, request);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task UpdatePlanAsync_NonIsoCurrency_ThrowsArgumentException()
    {
        var plan = new TariffPlan(Guid.NewGuid(), "P", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, Domain.Entities.TariffMode.SimpleComponents, _clock.UtcNow);
        _dbContext.TariffPlans.Add(plan);
        await _dbContext.SaveChangesAsync();
        var request = new UpdateTariffPlanRequest("P", "Electricity", "NOT-A-CURRENCY", null, null, 1, "SimpleComponents");

        var act = async () => await _service.UpdatePlanAsync(_userId, plan.Id, request);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task UpdatePlanAsync_NonexistentPlan_ThrowsNotFound_EvenWithBadInput()
    {
        var request = new UpdateTariffPlanRequest("P", "Electricity", "NOT-A-CURRENCY", null, null, 1, "SimpleComponents");

        var act = async () => await _service.UpdatePlanAsync(_userId, Guid.NewGuid(), request);

        await act.Should().ThrowAsync<TariffPlanNotFoundException>();
    }
}
