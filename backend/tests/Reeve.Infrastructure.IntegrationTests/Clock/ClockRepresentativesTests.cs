using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.IntegrationTests.Clock;

[Collection("InfrastructureIntegration")]
public sealed class ClockRepresentativesTests
{
    private static readonly DateTimeOffset FixedInstant =
        new(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);

    [Fact]
    public async Task HelperEvaluationWorker_now_interpolation_reads_injected_clock()
    {
        var clock = new TestClock(FixedInstant);
        var worker = BuildHelperWorker(clock);

        await using var db = await TestDbContextFactory.CreateAsync();

        var context = await worker.BuildExpressionContextForTestAsync(
            db,
            resolver: null,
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

    private static HelperEvaluationWorker BuildHelperWorker(ISystemClock clock)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var stateFeed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var options = Options.Create(new HelpersOptions());
        var queue = Substitute.For<IHelperEvaluationQueue>();
        var graphs = new HelperGraphs(new FakeConfigView<HelperState>(HelperState.Load([], [])),
            new FakeConfigView<DeviceState>(DeviceState.Load([])), queue, clock, NullLogger<HelperGraphs>.Instance);
        return new HelperEvaluationWorker(
            queue,
            scopeFactory,
            stateFeed,
            clock,
            options,
            graphs,
            new HelperTypedTreeCache(), HomeConfigs.Default, NullLogger<HelperEvaluationWorker>.Instance);
    }
}
