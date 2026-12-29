using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluatorResultTypeTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private readonly string _databaseName = Guid.NewGuid().ToString("N");
    private ServiceProvider _services = null!;
    private HelperEvaluator _evaluator = null!;

    public ValueTask InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
            .BuildServiceProvider();
        _evaluator = new HelperEvaluator(
            new FakeHelperEvaluationResolvers(new SourceNumber()),
            Options.Create(new HelpersOptions()),
            HelperTestGraphs.Empty(),
            new HelperTypedTreeCache(),
            HelperContexts.Builder(_services.GetRequiredService<IServiceScopeFactory>(), new FixedClock(Now), HomeConfigs.Default),
            NullLogger<HelperEvaluator>.Instance);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    private static HelperDefinition Definition(string body, string? resultType, int debounceMs = 0, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), "derived", null, HelperType.ExpressionDerived, resultType, body, debounceMs);

    private Task<HelperEvaluation> EvaluateAsync(string body, string? resultType) =>
        _evaluator.EvaluateAsync(Definition(body, resultType), CancellationToken.None);

    [Theory]
    [InlineData("${helper.source}", "Number", "3")]
    [InlineData("${helper.source}", "Number?", "3")]
    [InlineData("${helper.source} > 2", "Boolean", "true")]
    [InlineData("\"v\" + \"w\"", "String", "\"vw\"")]
    public async Task A_result_of_the_declared_term_or_its_non_null_form_is_stored(string body, string declared, string stored)
    {
        var evaluation = await EvaluateAsync(body, declared);

        evaluation.Status.Should().Be(HelperEvaluationStatus.Ok);
        evaluation.ValueJson.Should().Be(stored);
    }

    [Theory]
    [InlineData("${helper.source}", "Int")]
    [InlineData("${helper.source}", "String")]
    [InlineData("${helper.source} > 2", "Number")]
    public async Task A_result_of_another_term_is_not_stored_and_the_status_names_the_mismatch(string body, string declared)
    {
        var evaluation = await EvaluateAsync(body, declared);

        evaluation.ValueJson.Should().BeNull();
        evaluation.Status.Should().Be(HelperEvaluationStatus.EvaluationError);
        evaluation.Detail.Should().Contain("expression-result-type-mismatch");
    }

    [Fact]
    public async Task A_null_result_under_a_nullable_declared_type_is_written_as_the_value()
    {
        var evaluation = await EvaluateAsync("${helper.maybe}", "String?");

        evaluation.ValueJson.Should().Be("null");
        evaluation.Status.Should().Be(HelperEvaluationStatus.Ok);
    }

    [Theory]
    [InlineData("${helper.source}", null)]
    [InlineData("${helper.source}", "Int")]
    [InlineData("${device.Nowhere.light.brightness}", "Number")]
    public async Task A_helper_that_fails_is_debounced_like_any_other(string body, string? declared)
    {
        var evaluation = await _evaluator.EvaluateAsync(Definition(body, declared, debounceMs: 60_000), CancellationToken.None);

        evaluation.Debounce.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_helper_with_no_declared_result_type_is_not_evaluated_and_shows_why()
    {
        var evaluation = await EvaluateAsync("${helper.source}", null);

        evaluation.ValueJson.Should().BeNull();
        evaluation.Status.Should().Be(HelperEvaluationStatus.EvaluationError);
        evaluation.Detail.Should().Contain("result type");
    }

    [Fact]
    public async Task A_helper_whose_expression_reads_a_device_key_nothing_declares_shows_the_refusal()
    {
        var evaluation = await EvaluateAsync("${device.Nowhere.light.brightness}", "Number");

        evaluation.ValueJson.Should().BeNull();
        evaluation.Status.Should().Be(HelperEvaluationStatus.UnresolvedReference);
        evaluation.Detail.Should().Contain("device.Nowhere.light.brightness");
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }

    private sealed class SourceNumber : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(
                path => path,
                path => path.Segments switch
                {
                    ["source"] => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number"),
                    ["maybe"] => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String?"),
                    _ => NamespacePathCheckAnswer.No,
                }));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(
                paths.ToDictionary(path => path, path => path.Segments is ["maybe"] ? null : (object?)3d));
    }
}
