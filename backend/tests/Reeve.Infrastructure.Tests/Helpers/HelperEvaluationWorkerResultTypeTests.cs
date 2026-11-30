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

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationWorkerResultTypeTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private readonly string _databaseName = Guid.NewGuid().ToString("N");
    private ServiceProvider _services = null!;
    private HelperEvaluationWorker _worker = null!;

    public ValueTask InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
            .AddSingleton<IHelperResolver>(new SourceNumber())
            .BuildServiceProvider();
        _worker = new HelperEvaluationWorker(
            Substitute.For<IHelperEvaluationQueue>(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new FixedClock(Now),
            Options.Create(new HelpersOptions()),
            new InlineConfigActionRunner(),
            HelperWorkerTestGraphs.Empty(new FixedClock(Now), Substitute.For<IHelperEvaluationQueue>()),
            new ServingReplicaPhase(),
            new HelperTypedTreeCache(), HomeConfigs.Default, NullLogger<HelperEvaluationWorker>.Instance);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    private async Task<Guid> SeedAsync(string body, string? resultType, string valueJson = "null", int debounceMs = 0)
    {
        var id = Guid.NewGuid();
        await using var db = Open();
        var helper = new Helper(id, HelperType.ExpressionDerived, "derived", "derived", valueJson, "{}", null, Guid.NewGuid(), Now,
            resultType: resultType);
        helper.SetExpression(body, debounceMs, Now);
        db.Helpers.Add(helper);
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Helper> EvaluateAsync(string body, string? resultType, string valueJson = "null")
    {
        var id = await SeedAsync(body, resultType, valueJson);

        await _worker.ProcessRequestForTestAsync(new HelperEvaluationRequest(id, HelperTriggerSource.Device, Now), CancellationToken.None);
        await using var read = Open();
        return await read.Helpers.AsNoTracking().SingleAsync(h => h.Id == id);
    }

    private ReeveDbContext Open() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);

    [Theory]
    [InlineData("${helper.source}", "Number", "3")]
    [InlineData("${helper.source}", "Number?", "3")]
    [InlineData("${helper.source} > 2", "Boolean", "true")]
    [InlineData("\"v\" + \"w\"", "String", "\"vw\"")]
    public async Task A_result_of_the_declared_term_or_its_non_null_form_is_stored(string body, string declared, string stored)
    {
        var helper = await EvaluateAsync(body, declared);

        helper.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.Ok);
        helper.ValueJson.Should().Be(stored);
    }

    [Theory]
    [InlineData("${helper.source}", "Int")]
    [InlineData("${helper.source}", "String")]
    [InlineData("${helper.source} > 2", "Number")]
    public async Task A_result_of_another_term_is_not_stored_and_the_status_names_the_mismatch(string body, string declared)
    {
        var helper = await EvaluateAsync(body, declared);

        helper.ValueJson.Should().Be("null");
        helper.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.EvaluationError);
        helper.LastEvaluationDetail.Should().Contain("expression-result-type-mismatch");
    }

    [Fact]
    public async Task A_null_result_under_a_nullable_declared_type_is_written_as_the_value()
    {
        var helper = await EvaluateAsync("${helper.maybe}", "String?", valueJson: "\"rainbow\"");

        helper.ValueJson.Should().Be("null");
        helper.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.Ok);
    }

    [Theory]
    [InlineData("${helper.source}", null)]
    [InlineData("${helper.source}", "Int")]
    [InlineData("${device.Nowhere.light.brightness}", "Number")]
    public async Task A_helper_that_fails_is_debounced_like_any_other(string body, string? declared)
    {
        var id = await SeedAsync(body, declared, debounceMs: 60_000);

        foreach (var offsetMs in new[] { 0, 50, 120, 1_999 })
            await _worker.ProcessRequestForTestAsync(
                new HelperEvaluationRequest(id, HelperTriggerSource.Device, Now.AddMilliseconds(offsetMs)), CancellationToken.None);

        _worker.GetEvaluationsForHelper(id).Should().Be(1, "every request inside the window after the first is held for the trailing pass");
    }

    [Fact]
    public async Task A_helper_with_no_declared_result_type_is_not_evaluated_and_shows_why()
    {
        var helper = await EvaluateAsync("${helper.source}", null);

        helper.ValueJson.Should().Be("null");
        helper.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.EvaluationError);
        helper.LastEvaluationDetail.Should().Contain("result type");
    }

    [Fact]
    public async Task A_helper_whose_expression_reads_a_device_key_nothing_declares_shows_the_refusal()
    {
        var helper = await EvaluateAsync("${device.Nowhere.light.brightness}", "Number");

        helper.ValueJson.Should().Be("null");
        helper.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.UnresolvedReference);
        helper.LastEvaluationDetail.Should().Contain("device.Nowhere.light.brightness");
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
