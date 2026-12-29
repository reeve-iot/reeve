using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationResolverTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);

    private readonly ServiceProvider services;
    private readonly FakeLiveHelperValues values;
    private readonly HelperEvaluator evaluator;

    public HelperEvaluationResolverTests()
    {
        var database = Guid.NewGuid().ToString("N");
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        values = new FakeLiveHelperValues(scopes);
        evaluator = new HelperEvaluator(
            new HelperEvaluationResolvers(HelperContexts.Resolver(scopes, values)),
            Options.Create(new HelpersOptions()),
            HelperTestGraphs.Empty(),
            new HelperTypedTreeCache(),
            HelperContexts.Builder(scopes, new TestClock(Now), HomeConfigs.Default),
            NullLogger<HelperEvaluator>.Instance);
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();

    [Fact]
    public async Task One_pass_reads_the_grains_of_every_referenced_helper_once()
    {
        var first = Seed("a", "1");
        var second = Seed("b", "2");

        var evaluation = await evaluator.EvaluateAsync(Definition("${helper.a} + ${helper.b}"), CancellationToken.None);

        evaluation.ValueJson.Should().Be("3");
        values.Reads.Should().ContainSingle().Which.Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task The_type_and_the_value_of_a_read_helper_come_from_its_grain()
    {
        var id = Seed("a", "1");
        values.Held[id] = new HelperReading(
            HelperType.Boolean, null, "true", Now, HelperEvaluationStatus.Unknown, null, null, 7);

        var evaluation = await evaluator.EvaluateAsync(
            Definition("${helper.a}", "Boolean"), CancellationToken.None);

        evaluation.Status.Should().Be(HelperEvaluationStatus.Ok);
        evaluation.ValueJson.Should().Be("true");
    }

    [Fact]
    public async Task A_grain_that_does_not_answer_fails_the_pass_without_a_status()
    {
        Seed("a", "1");
        values.Failure = new TimeoutException("no answer");

        var evaluate = () => evaluator.EvaluateAsync(Definition("${helper.a}"), CancellationToken.None);

        await evaluate.Should().ThrowAsync<TimeoutException>();
    }

    private static HelperDefinition Definition(string body, string resultType = "Number") =>
        new(Guid.NewGuid(), "derived", null, HelperType.ExpressionDerived, resultType, body, 0);

    private Guid Seed(string name, string valueJson)
    {
        using var scope = services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var helper = new Helper(Guid.NewGuid(), HelperType.Number, name, name, valueJson, "{}", null, Guid.NewGuid(), Now);
        database.Helpers.Add(helper);
        database.SaveChanges();
        return helper.Id;
    }
}
