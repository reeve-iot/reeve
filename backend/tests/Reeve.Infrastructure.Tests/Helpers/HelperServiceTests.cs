#pragma warning disable CA1861 // Avoid constant arrays as arguments
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperServiceTests : IAsyncDisposable
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 5, 21, 10, 0, 0, TimeSpan.Zero));

    private readonly ReeveDbContext _dbContext;
    private readonly SaveChangesCountingInterceptor _saveChangesInterceptor;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InfrastructureDeviceStateFeed _stateFeed;

    private readonly ConcurrentBag<DeviceStateSnapshot> _capturedEvents = new();

    private readonly HelpersOptions _defaultOptions = new() { MaxHelpers = 500 };

    private HelperService CreateService(HelpersOptions? options = null, IHelperEvaluationQueue? queue = null, HelperTypedTreeCache? treeCache = null)
    {
        var opts = Options.Create(options ?? _defaultOptions);
        return new HelperService(
            _scopeFactory,
            _stateFeed,
            _clock,
            opts,
            NullLogger<HelperService>.Instance,
            NullLogger<HelperCoalescer>.Instance,
            ExpressionDependencyWalker.Instance,
            queue ?? new NoOpHelperEvaluationQueue(),
            treeCache ?? new HelperTypedTreeCache(),
                HomeConfigs.Default);
    }

    private readonly string _dbName = Guid.NewGuid().ToString();

    private DbContextOptions<ReeveDbContext> BuildDbOptions() =>
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(_dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(_saveChangesInterceptor)
            .Options;

    public HelperServiceTests()
    {
        _saveChangesInterceptor = new SaveChangesCountingInterceptor();
        _dbContext = new ReeveDbContext(BuildDbOptions());

        _scopeFactory = Substitute.For<IServiceScopeFactory>();
        _scopeFactory.CreateScope().Returns(_ =>
        {
            var ctx = new ReeveDbContext(BuildDbOptions());
            var sp = Substitute.For<IServiceProvider>();
            sp.GetService(typeof(ReeveDbContext)).Returns(ctx);
            var sc = Substitute.For<IServiceScope>();
            sc.ServiceProvider.Returns(sp);
            return sc;
        });

        _stateFeed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        _stateFeed.Subscribe((snapshot, _) =>
        {
            _capturedEvents.Add(snapshot);
            return Task.CompletedTask;
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _dbContext.DisposeAsync();
    }

    [Fact]
    public async Task DeleteAsync_drops_the_typed_tree_held_for_the_helper()
    {
        var cache = new HelperTypedTreeCache();
        var svc = CreateService(treeCache: cache);
        var dto = await svc.CreateAsync(BooleanInput("vacation_mode", "false"), CancellationToken.None);
        cache.Store(dto.Id, new HelperTypingInputs("1 + 2", "Int", ""), ExpressionTyper.Type("1 + 2", new ExpressionTypingScope.Builder().Build()).Tree!);

        await svc.DeleteAsync(dto.Id, CancellationToken.None);

        cache.HeldFor(dto.Id).Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_Boolean_returns_correct_dto()
    {
        var svc = CreateService();
        var input = BooleanInput("vacation_mode", "false");

        var dto = await svc.CreateAsync(input, CancellationToken.None);

        dto.Should().NotBeNull();
        dto.Type.Should().Be("Boolean");
        dto.Name.Should().Be("vacation_mode");
        dto.ValueJson.Should().Be("false");
        dto.Id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task CreateAsync_Number_returns_correct_dto()
    {
        var svc = CreateService();
        var input = NumberInput("thermostat_target", "21.5", """{"min":10.0,"max":30.0}""");

        var dto = await svc.CreateAsync(input, CancellationToken.None);

        dto.Type.Should().Be("Number");
        dto.ValueJson.Should().StartWith("21.5");
    }

    [Fact]
    public async Task CreateAsync_Counter_returns_correct_dto()
    {
        var svc = CreateService();
        var input = CounterInput("button_presses", "0", """{"min":0,"max":100,"wrapAround":false}""");

        var dto = await svc.CreateAsync(input, CancellationToken.None);

        dto.Type.Should().Be("Counter");
        dto.Name.Should().Be("button_presses");
        dto.ValueJson.Should().Be("0");
    }

    [Theory]
    [InlineData("1798135200", "1798135200")]
    [InlineData("\"2026-12-24T18:00:00Z\"", "1798135200")]
    [InlineData("\"2026-12-24T19:00:00+01:00\"", "1798135200")]
    public async Task CreateAsync_DateTime_stores_epoch_seconds(string submitted, string expected)
    {
        var svc = CreateService();
        var input = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.DateTime,
            "holiday_until",
            "Holiday until",
            submitted,
            "{}",
            null,
            _userId);

        var dto = await svc.CreateAsync(input, CancellationToken.None);

        dto.Type.Should().Be("DateTime");
        dto.ValueJson.Should().Be(expected);
    }

    [Theory]
    [InlineData("\"not a timestamp\"")]
    [InlineData("true")]
    [InlineData("1798135200.5")]
    [InlineData("-1")]
    public async Task CreateAsync_DateTime_refuses_a_value_that_is_not_an_instant(string submitted)
    {
        var svc = CreateService();
        var input = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.DateTime,
            "holiday_until",
            "Holiday until",
            submitted,
            "{}",
            null,
            _userId);

        var act = async () => await svc.CreateAsync(input, CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
    }

    [Fact]
    public async Task SetValueAsync_Number_out_of_range_throws_invalid_value()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(
            NumberInput("temp", "20", """{"min":0.0,"max":100.0}"""),
            CancellationToken.None);

        var act = async () => await svc.SetValueAsync(created.Id, "999", CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>()
            .WithMessage("*value_out_of_range*");
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    public async Task SetValueAsync_Number_non_finite_throws_invalid_value(string nonFinite)
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(NumberInput("big", "0", "{}"), CancellationToken.None);

        var act = async () => await svc.SetValueAsync(created.Id, nonFinite, CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>()
            .WithMessage("*finite*");
    }

    [Fact]
    public async Task SetValueAsync_malformed_json_does_not_leak_parser_internals()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(NumberInput("n", "0", "{}"), CancellationToken.None);

        var act = async () => await svc.SetValueAsync(created.Id, "{ this is : not json", CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<HelperInvalidValueDomainException>()).Which;
        ex.Message.Should().Be("Helper value is not valid JSON.");
    }

    [Theory]
    [InlineData("@@@ !!! ^^^")]
    [InlineData("((${a.b.c}")]
    [InlineData("1 +")]
    public async Task CreateAsync_ExpressionDerived_with_invalid_syntax_throws(string badExpression)
    {
        var svc = CreateService();
        var input = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.ExpressionDerived,
            "broken_expr",
            "Broken Expr",
            "false",
            "{}",
            null,
            _userId,
            ExpressionBody: badExpression,
            EvaluationDebounceMs: 0,
            ResultType: "Int");

        var act = async () => await svc.CreateAsync(input, CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>()
            .WithMessage("*Expression body is not valid*");
    }

    [Fact]
    public async Task CreateAsync_ExpressionDerived_with_valid_syntax_succeeds()
    {
        var svc = CreateService();
        var input = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.ExpressionDerived,
            "ok_expr",
            "Ok Expr",
            "false",
            "{}",
            null,
            _userId,
            ExpressionBody: "1 + 2",
            EvaluationDebounceMs: 0,
            ResultType: "Int");

        var dto = await svc.CreateAsync(input, CancellationToken.None);

        dto.Should().NotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateAsync_ExpressionDerived_with_empty_value_succeeds(string emptyValue)
    {
        var svc = CreateService();
        var input = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.ExpressionDerived,
            "derived_no_value",
            "Derived No Value",
            emptyValue,
            "{}",
            null,
            _userId,
            ExpressionBody: "1 + 2",
            EvaluationDebounceMs: 0,
            ResultType: "Int");

        var dto = await svc.CreateAsync(input, CancellationToken.None);

        dto.Should().NotBeNull();
        dto.Type.Should().Be("ExpressionDerived");
    }

    private HelperCreateInput Derived(string name, string body, string? resultType, HelperType type = HelperType.ExpressionDerived) =>
        new(Guid.NewGuid(), type, name, name, "", "{}", null, _userId, ExpressionBody: body, EvaluationDebounceMs: 0,
            ResultType: resultType);

    [Fact]
    public async Task CreateAsync_ExpressionDerived_keeps_the_declared_result_type_on_its_dto()
    {
        var dto = await CreateService().CreateAsync(Derived("score", "1 + 2", "Int"), CancellationToken.None);

        dto.ResultType.Should().Be("Int");
        (await CreateService().GetAsync(dto.Id, CancellationToken.None))!.ResultType.Should().Be("Int");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Json")]
    [InlineData("int")]
    [InlineData("Collection<Json?>")]
    [InlineData("LightDevice")]
    public async Task CreateAsync_ExpressionDerived_requires_a_result_type_that_is_a_library_scalar_term_or_a_collection_of_one(string? resultType)
    {
        var act = async () => await CreateService().CreateAsync(Derived("score", "1 + 2", resultType), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*result type*");
    }

    [Theory]
    [InlineData(HelperType.Boolean)]
    [InlineData(HelperType.Counter)]
    public async Task CreateAsync_of_a_value_helper_refuses_a_result_type(HelperType type)
    {
        var input = new HelperCreateInput(Guid.NewGuid(), type, "value", "value", type == HelperType.Boolean ? "true" : "0", "{}",
            null, _userId, ResultType: "Int");

        var act = async () => await CreateService().CreateAsync(input, CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*result type*");
    }

    [Fact]
    public async Task CreateAsync_attached_to_a_device_that_does_not_exist_is_refused_and_stores_nothing()
    {
        var input = new HelperCreateInput(Guid.NewGuid(), HelperType.Boolean, "away", "Away", "true", "{}", Guid.NewGuid(), _userId);

        var act = async () => await CreateService().CreateAsync(input, CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
        (await _dbContext.Helpers.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task UpdateAsync_of_a_value_helper_refuses_a_result_type_and_keeps_the_helper_unchanged()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(
            new HelperCreateInput(Guid.NewGuid(), HelperType.Counter, "visits", "Visits", "0", "{}", null, _userId), CancellationToken.None);

        var act = async () => await svc.UpdateAsync(created.Id, new HelperUpdateInput("Visits", "{}", ResultType: "Int"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
        (await svc.GetAsync(created.Id, CancellationToken.None))!.ResultType.Should().BeNull();
    }

    [Theory]
    [InlineData("1 + 2", "Number")]
    [InlineData("1.5 + 2", "Int")]
    [InlineData("1 + 2", "Boolean")]
    [InlineData("1 + 2", "Collection<Int>")]
    [InlineData("\"a\"", "Int")]
    public async Task CreateAsync_ExpressionDerived_refuses_an_expression_whose_result_term_is_not_the_declared_one(string body, string declared)
    {
        var act = async () => await CreateService().CreateAsync(Derived("score", body, declared), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*expression-result-type-mismatch*");
    }

    [Theory]
    [InlineData("1 + 2", "Int")]
    [InlineData("1 + 2", "Int?")]
    [InlineData("1.5 + 2", "Number")]
    [InlineData("\"a\" + \"b\"", "String?")]
    [InlineData("1 > 0", "Boolean")]
    public async Task CreateAsync_ExpressionDerived_admits_the_declared_term_and_its_nullable_form(string body, string declared)
    {
        var dto = await CreateService().CreateAsync(Derived("score", body, declared), CancellationToken.None);

        dto.ResultType.Should().Be(declared);
    }

    [Theory]
    [InlineData("${device.Nowhere.light.brightness} + 1", "Number")]
    [InlineData("1 == \"a\"", "Boolean")]
    [InlineData("\"a\" - 1", "String")]
    [InlineData("${now.hour} && true", "Boolean")]
    [InlineData("${helper.missing} > 1", "Boolean")]
    public async Task CreateAsync_ExpressionDerived_refuses_an_expression_that_does_not_type(string body, string declared)
    {
        var svc = CreateService();
        var act = async () => await svc.CreateAsync(Derived("score", body, declared), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*expression-*");
        (await svc.ListAsync(null, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateAsync_refuses_a_new_expression_that_does_not_type()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(Derived("score", "1 + 2", "Int"), CancellationToken.None);

        var act = async () => await svc.UpdateAsync(created.Id,
            new HelperUpdateInput("Score", "{}", ExpressionBody: "${device.Nowhere.light.brightness}"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*expression-*");
        (await svc.GetAsync(created.Id, CancellationToken.None))!.ExpressionBody.Should().Be("1 + 2");
    }

    [Fact]
    public async Task UpdateAsync_renames_a_helper_whose_stored_expression_no_longer_types_when_the_expression_is_resent_unchanged()
    {
        var broken = new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, "broken", "Broken", "null", "{}", null,
            _userId, _clock.UtcNow, resultType: "Number");
        broken.SetExpression("${device.Gone.light.brightness} + 1", 100, _clock.UtcNow);
        _dbContext.Helpers.Add(broken);
        await _dbContext.SaveChangesAsync();

        var dto = await CreateService().UpdateAsync(broken.Id,
            new HelperUpdateInput("Renamed", "{}", ExpressionBody: "${device.Gone.light.brightness} + 1", EvaluationDebounceMs: 250),
            CancellationToken.None);

        dto.DisplayName.Should().Be("Renamed");
        dto.ExpressionBody.Should().Be("${device.Gone.light.brightness} + 1");
        dto.EvaluationDebounceMs.Should().Be(250);
    }

    [Fact]
    public async Task UpdateAsync_declares_a_result_type_for_a_helper_that_has_none_when_its_expression_types_to_it()
    {
        var untyped = new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, "untyped", "Untyped", "null", "{}", null,
            _userId, _clock.UtcNow);
        untyped.SetExpression("1 + 2", 100, _clock.UtcNow);
        _dbContext.Helpers.Add(untyped);
        await _dbContext.SaveChangesAsync();
        var svc = CreateService();

        var wrong = async () => await svc.UpdateAsync(untyped.Id,
            new HelperUpdateInput("Untyped", "{}", ExpressionBody: "1 + 2", ResultType: "Boolean"), CancellationToken.None);
        await wrong.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*expression-result-type-mismatch*");

        var declared = await svc.UpdateAsync(untyped.Id,
            new HelperUpdateInput("Untyped", "{}", ExpressionBody: "1 + 2", ResultType: "Int"), CancellationToken.None);
        declared.ResultType.Should().Be("Int");

        var retype = async () => await svc.UpdateAsync(untyped.Id,
            new HelperUpdateInput("Untyped", "{}", ResultType: "Number"), CancellationToken.None);
        await retype.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*result type*");
    }

    [Fact]
    public async Task UpdateAsync_refuses_to_declare_a_result_type_for_a_helper_with_no_stored_body()
    {
        var bodiless = new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, "bodiless", "Bodiless", "null", "{}", null,
            _userId, _clock.UtcNow);
        _dbContext.Helpers.Add(bodiless);
        await _dbContext.SaveChangesAsync();

        var act = async () => await CreateService().UpdateAsync(bodiless.Id,
            new HelperUpdateInput("Bodiless", "{}", ResultType: "Int"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*body*");
        (await CreateService().GetAsync(bodiless.Id, CancellationToken.None))!.ResultType.Should().BeNull();
    }

    [Fact]
    public async Task UpdateAsync_renames_a_helper_that_has_no_result_type()
    {
        var untyped = new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, "untyped", "Untyped", "null", "{}", null,
            _userId, _clock.UtcNow);
        untyped.SetExpression("1 + 2", 100, _clock.UtcNow);
        _dbContext.Helpers.Add(untyped);
        await _dbContext.SaveChangesAsync();

        var dto = await CreateService().UpdateAsync(untyped.Id,
            new HelperUpdateInput("Renamed", "{}", ExpressionBody: "1 + 2"), CancellationToken.None);

        dto.DisplayName.Should().Be("Renamed");
        dto.ResultType.Should().BeNull();
    }

    [Fact]
    public async Task UpdateAsync_refuses_to_change_the_result_type_and_accepts_the_one_it_has()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(Derived("score", "1 + 2", "Int"), CancellationToken.None);

        var change = async () => await svc.UpdateAsync(created.Id, new HelperUpdateInput("Score", "{}", ResultType: "Number"), CancellationToken.None);
        await change.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*result type*");

        var same = await svc.UpdateAsync(created.Id, new HelperUpdateInput("Score", "{}", ResultType: "Int"), CancellationToken.None);
        same.ResultType.Should().Be("Int");
        (await svc.UpdateAsync(created.Id, new HelperUpdateInput("Score again", "{}"), CancellationToken.None)).ResultType.Should().Be("Int");
    }

    [Fact]
    public async Task UpdateAsync_refuses_a_new_expression_whose_result_term_is_not_the_declared_one()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(Derived("score", "1 + 2", "Int"), CancellationToken.None);

        var act = async () => await svc.UpdateAsync(created.Id, new HelperUpdateInput("Score", "{}", ExpressionBody: "1.5 + 2"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>().WithMessage("*expression-result-type-mismatch*");
        (await svc.GetAsync(created.Id, CancellationToken.None))!.ExpressionBody.Should().Be("1 + 2");
    }

    [Fact]
    public async Task UpdateAsync_replaces_the_expression_with_one_of_the_declared_term()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(Derived("score", "1 + 2", "Int"), CancellationToken.None);

        var updated = await svc.UpdateAsync(created.Id, new HelperUpdateInput("Score", "{}", ExpressionBody: "4 * 2"), CancellationToken.None);

        updated.ExpressionBody.Should().Be("4 * 2");
        updated.ResultType.Should().Be("Int");
    }

    [Fact]
    public async Task SetValueAsync_Boolean_with_non_bool_json_throws()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(BooleanInput("flag", "false"), CancellationToken.None);

        var act = async () => await svc.SetValueAsync(created.Id, "\"yes\"", CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>()
            .WithMessage("*Boolean helper accepts only true or false*");
    }

    [Fact]
    public async Task SetValueAsync_Boolean_valid_true_succeeds()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(BooleanInput("flag", "false"), CancellationToken.None);

        var dto = await svc.SetValueAsync(created.Id, "true", CancellationToken.None);

        dto.ValueJson.Should().Be("true");
    }

    [Fact]
    public async Task IncrementAsync_counter_wrap_around_wraps_from_max_to_min()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(
            CounterInput("wrap_counter", "10", """{"min":0,"max":10,"wrapAround":true}"""),
            CancellationToken.None);

        await svc.IncrementAsync(created.Id, 1, CancellationToken.None);
        await svc.FlushCoalescerAsync();

        var dto = await svc.GetAsync(created.Id, CancellationToken.None);
        dto!.ValueJson.Should().Be("0");
    }

    [Fact]
    public async Task IncrementAsync_counter_clamp_at_max_when_no_wrap()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(
            CounterInput("clamp_counter", "10", """{"min":0,"max":10,"wrapAround":false}"""),
            CancellationToken.None);

        await svc.IncrementAsync(created.Id, 5, CancellationToken.None);
        await svc.FlushCoalescerAsync();

        var dto = await svc.GetAsync(created.Id, CancellationToken.None);
        dto!.ValueJson.Should().Be("10");
    }

    [Fact]
    public async Task IncrementAsync_on_non_counter_throws_not_a_counter()
    {
        var svc = CreateService();
        var boolHelper = await svc.CreateAsync(BooleanInput("flag", "false"), CancellationToken.None);

        var act = async () => await svc.IncrementAsync(boolHelper.Id, 1, CancellationToken.None);

        await act.Should().ThrowAsync<HelperNotACounterDomainException>();
    }

    [Theory]
    [InlineData("valid_name")]
    [InlineData("a")]
    [InlineData("abc123")]
    [InlineData("a_b_c")]
    public async Task CreateAsync_valid_name_succeeds(string name)
    {
        var svc = CreateService();
        var input = BooleanInput(name, "false");
        var dto = await svc.CreateAsync(input, CancellationToken.None);
        dto.Name.Should().Be(name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Has Spaces")]
    [InlineData("UPPERCASE")]
    [InlineData("has-hyphen")]
    [InlineData("has.dot")]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    public async Task CreateAsync_invalid_name_throws(string invalidName)
    {
        var svc = CreateService();
        var input = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.Boolean,
            invalidName,
            "Test Helper",
            "false",
            "{}",
            null,
            _userId);

        var act = async () => await svc.CreateAsync(input, CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidNameDomainException>();
    }

    [Fact]
    public async Task CreateAsync_exceeding_MaxHelpers_throws_limit_reached()
    {
        var svc = CreateService(new HelpersOptions { MaxHelpers = 3 });

        await svc.CreateAsync(BooleanInput("h1", "false"), CancellationToken.None);
        await svc.CreateAsync(BooleanInput("h2", "false"), CancellationToken.None);
        await svc.CreateAsync(BooleanInput("h3", "false"), CancellationToken.None);

        var act = async () => await svc.CreateAsync(BooleanInput("h4", "false"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperLimitReachedDomainException>()
            .WithMessage("*Helper limit reached*");
    }

    [Fact]
    public async Task SetValueAsync_emits_exactly_one_event_with_correct_shape()
    {
        _capturedEvents.Clear();
        var svc = CreateService();
        var created = await svc.CreateAsync(BooleanInput("vacation_mode", "false"), CancellationToken.None);

        await svc.SetValueAsync(created.Id, "true", CancellationToken.None);

        _capturedEvents.Should().HaveCount(1);
        var evt = _capturedEvents.Single();

        evt.SourceId.Should().StartWith("helper:");
        evt.SourceId.Should().Contain(created.Id.ToString("D"));
        evt.LogicalDeviceId.Should().Be(created.Id);

        var json = System.Text.Json.JsonDocument.Parse(evt.StateJson!);
        json.RootElement.GetProperty("SourceType").GetString().Should().Be("helper");
        json.RootElement.GetProperty("PropertyKey").GetString().Should().Be("value");
        json.RootElement.GetProperty("PreviousValue").GetString().Should().Be("false");
        json.RootElement.GetProperty("NewValue").GetString().Should().Be("true");
    }

    [Fact]
    public async Task IncrementAsync_1000_concurrent_calls_coalesce_correctly()
    {
        _capturedEvents.Clear();

        var svc = CreateService();
        var created = await svc.CreateAsync(
            CounterInput("big_counter", "0", """{"min":0,"max":100000}"""),
            CancellationToken.None);

        _saveChangesInterceptor.Reset();
        _capturedEvents.Clear();

        const int n = 1000;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var tasks = new Task[n];
        for (int i = 0; i < n; i++)
        {
            tasks[i] = svc.IncrementAsync(created.Id, 1, CancellationToken.None);
        }

        await Task.WhenAll(tasks);

        await svc.FlushCoalescerAsync();
        elapsed.Stop();

        var dto = await svc.GetAsync(created.Id, CancellationToken.None);
        dto!.ValueJson.Should().Be("1000", "all 1000 increments of delta=1 should be applied");

        var flushes = 1 + (int)(elapsed.Elapsed / HelperCoalescer.Window) + 1;
        _saveChangesInterceptor.SaveChangesCount.Should().BeLessThanOrEqualTo(flushes,
            $"coalescing must collapse 1000 increments over {elapsed.Elapsed} into one save per debounce window");

        _capturedEvents.Count.Should().BeGreaterThanOrEqualTo(1,
            "at least one event must be emitted");
        _capturedEvents.Count.Should().BeLessThanOrEqualTo(flushes,
            "coalescing must limit event volume to one event per flush");
    }

    [Fact]
    public async Task Counter_increments_with_no_loss_under_concurrent_load()
    {
        var svc = CreateService();
        var created = await svc.CreateAsync(
            CounterInput("stress_counter", "0", """{"min":0,"max":100000}"""),
            CancellationToken.None);
        _saveChangesInterceptor.Reset();
        _capturedEvents.Clear();

        const int outerIterations = 2;
        const int innerConcurrency = 200;
        const int expectedTotal = outerIterations * innerConcurrency;

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        for (int outer = 0; outer < outerIterations; outer++)
        {
            var tasks = new Task[innerConcurrency];
            for (int inner = 0; inner < innerConcurrency; inner++)
                tasks[inner] = svc.IncrementAsync(created.Id, 1, CancellationToken.None);
            await Task.WhenAll(tasks);
            await svc.FlushCoalescerAsync();
        }
        elapsed.Stop();

        var dto = await svc.GetAsync(created.Id, CancellationToken.None);
        var actualSaves = _saveChangesInterceptor.SaveChangesCount;
        dto!.ValueJson.Should().Be(
            expectedTotal.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"all {expectedTotal} increments of delta=1 must be applied with zero loss (saves={actualSaves})");
        var windows = (int)(elapsed.Elapsed / HelperCoalescer.Window);
        actualSaves.Should().BeLessThanOrEqualTo(outerIterations + windows + 1,
            $"coalescing must collapse {expectedTotal} increments over {elapsed.Elapsed} into one save per burst plus at most one per debounce window; a synchronous flush cancels armed timers");
    }

    [Fact]
    public void HelperType_enum_reserved_values_are_stable()
    {
        ((int)HelperType.Boolean).Should().Be(0);
        ((int)HelperType.Number).Should().Be(1);
        ((int)HelperType.Counter).Should().Be(2);
        ((int)HelperType.DateTime).Should().Be(3);
        ((int)HelperType.ExpressionDerived).Should().Be(5);
        Enum.IsDefined(typeof(HelperType), 4).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_duplicate_name_same_scope_throws()
    {
        var svc = CreateService();
        await svc.CreateAsync(BooleanInput("flag", "false"), CancellationToken.None);

        var act = async () => await svc.CreateAsync(BooleanInput("flag", "false"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperDuplicateNameDomainException>();
    }

    [Fact]
    public async Task CreateAsync_same_name_different_scope_succeeds()
    {
        var logicalDevice = new LogicalDevice(
            Guid.NewGuid(),
            "Light",
            "Kitchen Light",
            null,
            new DeviceSource(Guid.NewGuid(), "test-src", "Light", "1.0", _clock.UtcNow),
            _clock.UtcNow);
        _dbContext.LogicalDevices.Add(logicalDevice);
        await _dbContext.SaveChangesAsync();
        _saveChangesInterceptor.Reset();

        var svc = CreateService();

        await svc.CreateAsync(BooleanInput("flag", "false"), CancellationToken.None);

        var attachedInput = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.Boolean,
            "flag",
            "Flag",
            "false",
            "{}",
            logicalDevice.Id,
            _userId);

        var act = async () => await svc.CreateAsync(attachedInput, CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task CreateAsync_ExpressionDerived_enqueues_initial_evaluation()
    {
        var queue = new NoOpHelperEvaluationQueue();
        var svc = CreateService(queue: queue);

        var input = new HelperCreateInput(
            Guid.NewGuid(),
            HelperType.ExpressionDerived,
            "expr_helper",
            "Expr Helper",
            "false",
            "{}",
            null,
            _userId,
            ExpressionBody: "true",
            EvaluationDebounceMs: 0,
            ResultType: "Boolean");

        var dto = await svc.CreateAsync(input, CancellationToken.None);

        queue.Captured.Should().ContainSingle(r => r.HelperId == dto.Id && r.TriggerSource == "user",
            "an ExpressionDerived helper must be queued for initial evaluation immediately after creation");
    }

    [Fact]
    public async Task CreateAsync_Boolean_does_not_enqueue_evaluation()
    {
        var queue = new NoOpHelperEvaluationQueue();
        var svc = CreateService(queue: queue);

        await svc.CreateAsync(BooleanInput("flag1", "false"), CancellationToken.None);

        queue.Captured.Should().BeEmpty("non-expression helpers must not be queued for evaluation");
    }

    private HelperCreateInput BooleanInput(string name, string valueJson) =>
        new(Guid.NewGuid(), HelperType.Boolean, name, name, valueJson, "{}", null, _userId);

    private HelperCreateInput NumberInput(string name, string valueJson, string configJson) =>
        new(Guid.NewGuid(), HelperType.Number, name, name, valueJson, configJson, null, _userId);

    private HelperCreateInput CounterInput(string name, string valueJson, string configJson) =>
        new(Guid.NewGuid(), HelperType.Counter, name, name, valueJson, configJson, null, _userId);
}

internal sealed class SaveChangesCountingInterceptor : SaveChangesInterceptor
{
    private int _saveChangesCount;

    public int SaveChangesCount => _saveChangesCount;

    public void Reset() => Interlocked.Exchange(ref _saveChangesCount, 0);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _saveChangesCount);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

internal static class TestHelperMetrics
{
    public static HelperMetrics Create() => new(new NoOpMeterFactory());

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _meters)
                meter.Dispose();
        }
    }
}

internal sealed class NoOpHelperEvaluationQueue : IHelperEvaluationQueue
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<HelperEvaluationRequest> _captured = new();

    public IReadOnlyCollection<HelperEvaluationRequest> Captured => _captured;
    public int Count => _captured.Count;

    public void Enqueue(HelperEvaluationRequest request) => _captured.Enqueue(request);

    public ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(new HelperEvaluationRequest(Guid.Empty, "none", DateTimeOffset.MinValue));
}
