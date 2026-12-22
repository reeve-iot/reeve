using Cronos;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Household.Reconciling;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class CronTriggerTests
{
    private readonly HomeConfigProvider _homeConfig = HomeConfigs.Provider();

    [Fact]
    public void ComputeNextOccurrence_WithWarsawZone_FiresAtLocalSevenAm_NotUtc()
    {
        var expression = CronExpression.Parse("0 7 * * *");
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        var now = new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);

        var next = CronTriggerPlugin.ComputeNextOccurrence(expression, now, warsaw);

        next.Should().NotBeNull();
        next!.Value.Should().Be(new DateTimeOffset(2026, 6, 15, 5, 0, 0, TimeSpan.Zero));
        next.Value.Should().NotBe(new DateTimeOffset(2026, 6, 15, 7, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void ComputeNextOccurrence_WithUtcZone_MatchesPlainUtcSchedule()
    {
        var expression = CronExpression.Parse("0 7 * * *");
        var now = new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);

        var next = CronTriggerPlugin.ComputeNextOccurrence(expression, now, TimeZoneInfo.Utc);

        next.Should().Be(new DateTimeOffset(2026, 6, 15, 7, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void ComputeNextOccurrence_WarsawSpringForward_FiresAtTransitionInstant_WhenLocalTimeIsSkipped()
    {
        var expression = CronExpression.Parse("30 2 * * *");
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        var now = new DateTimeOffset(2026, 3, 29, 0, 0, 0, TimeSpan.Zero);

        var next = CronTriggerPlugin.ComputeNextOccurrence(expression, now, warsaw);

        next.Should().Be(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void ComputeNextOccurrence_WarsawFallBack_AmbiguousLocalTime_FiresExactlyOnce()
    {
        var expression = CronExpression.Parse("30 2 * * *");
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

        var beforeTransition = new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero);
        var first = CronTriggerPlugin.ComputeNextOccurrence(expression, beforeTransition, warsaw);
        first.Should().Be(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero));

        var afterFirst = CronTriggerPlugin.ComputeNextOccurrence(expression, first!.Value, warsaw);
        afterFirst.Should().Be(new DateTimeOffset(2026, 10, 26, 1, 30, 0, TimeSpan.Zero));
        afterFirst.Should().NotBe(new DateTimeOffset(2026, 10, 25, 1, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void ResolveTimeZone_ReturnsConfiguredHomeZone()
    {
        _homeConfig.Install(HomeIn("Europe/Warsaw"));

        var zone = CreateSut().ResolveTimeZone();

        zone.Should().Be(TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw"));
    }

    [Fact]
    public void ResolveTimeZone_WithInvalidTimeZoneId_FallsBackToUtc_WithoutThrowing()
    {
        _homeConfig.Install(HomeIn("Not/A_Real_Zone"));
        var sut = CreateSut();

        var act = () => sut.ResolveTimeZone();

        act.Should().NotThrow().Subject.Should().Be(TimeZoneInfo.Utc);
    }

    [Fact]
    public void ResolveTimeZone_WithNoHome_FallsBackToUtc()
    {
        var zone = CreateSut().ResolveTimeZone();

        zone.Should().Be(TimeZoneInfo.Utc);
    }

    [Fact]
    public async Task YearlySchedule_BeyondTheTimerLimit_StillFiresAtItsOccurrence()
    {
        _homeConfig.Install(HomeIn("UTC"));
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero));
        var fired = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sut = new CronTriggerPlugin(
            new Dictionary<string, string> { ["cronExpression"] = "0 0 1 1 *" },
            _homeConfig,
            Substitute.For<ILogger<CronTriggerPlugin>>(),
            time);
        await sut.StartAsync(
            new TriggerContext(Guid.NewGuid(), (_, _, _) => { fired.TrySetResult(time.GetUtcNow()); return Task.CompletedTask; }),
            CancellationToken.None);

        time.Advance(TimeSpan.FromDays(366));

        var firedAt = await fired.Task.WaitAsync(TimeSpan.FromSeconds(10));
        firedAt.Should().BeOnOrAfter(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await sut.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_fire_that_throws_is_logged_and_the_schedule_fires_again_at_its_next_occurrence()
    {
        _homeConfig.Install(HomeIn("UTC"));
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero));
        var logger = Substitute.For<ILogger<CronTriggerPlugin>>();
        var fires = 0;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sut = new CronTriggerPlugin(
            new Dictionary<string, string> { ["cronExpression"] = "0 * * * *" }, _homeConfig, logger, time);
        await sut.StartAsync(
            new TriggerContext(Guid.NewGuid(), (_, _, _) =>
            {
                if (Interlocked.Increment(ref fires) == 1) throw new InvalidOperationException("the fire fell over");
                second.TrySetResult();
                return Task.CompletedTask;
            }),
            CancellationToken.None);

        time.Advance(TimeSpan.FromHours(1));
        time.Advance(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromHours(1));

        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments())
            .Should().ContainSingle(args => (LogLevel)args[0]! == LogLevel.Error && args[3] is InvalidOperationException);
        await sut.StopAsync(CancellationToken.None);
    }

    private static HomeConfig HomeIn(string timeZoneId) => new("Home", 0, 0, 100, timeZoneId, null, null);

    private CronTriggerPlugin CreateSut() => new(
        new Dictionary<string, string> { ["cronExpression"] = "0 7 * * *" },
        _homeConfig,
        Substitute.For<ILogger<CronTriggerPlugin>>());
}
