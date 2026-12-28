using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Core.Expressions;
using Reeve.Tests.Shared;
using NSubstitute;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.IntegrationTests.Clock;

[Collection("InfrastructureIntegration")]
public sealed class ClockRepresentativesTests
{
    private static readonly DateTimeOffset FixedInstant =
        new(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);

    [Fact]
    public async Task Helper_evaluation_now_interpolation_reads_injected_clock()
    {
        var clock = new TestClock(FixedInstant);
        var builder = HelperContexts.Builder(Substitute.For<IServiceScopeFactory>(), clock);

        var context = await builder.BuildAsync(
            helperResolver: null,
            referencedDeviceNames: new HashSet<string>(StringComparer.Ordinal),
            expressionBody: "${now.epoch}",
            CancellationToken.None);

        (await Evaluate("${now.epoch}", context)).Should().Be(FixedInstant.ToUnixTimeSeconds());
        (await Evaluate("${now.year}", context)).Should().Be(2001L);
    }

    private static async Task<object?> Evaluate(string expression, HelperExpressionScope scope)
    {
        var typed = ExpressionTyper.Type(expression, scope.Typing);
        typed.Tree.Should().NotBeNull();
        return TypedExpressionEvaluator.Evaluate(typed.Tree!, await scope.EvaluationAsync(typed.Tree!, CancellationToken.None));
    }
}
