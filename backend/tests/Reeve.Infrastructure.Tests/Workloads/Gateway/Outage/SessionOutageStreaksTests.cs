using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Outage;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Outage;

public sealed class SessionOutageStreaksTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(90);
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid A = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid B = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private readonly SessionOutageStreaks _streaks = new(Grace);

    [Fact]
    public void Present_None()
    {
        _streaks.Observe(A, AdapterSessionReading.Present, T0).Record.Should().BeFalse();
        _streaks.Observe(A, AdapterSessionReading.Present, T0 + Grace * 2).Record.Should().BeFalse();
    }

    [Fact]
    public void AbsentWithinGrace_None()
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0).Record.Should().BeFalse();
        _streaks.Observe(A, AdapterSessionReading.Absent, T0 + Grace - TimeSpan.FromSeconds(1)).Record.Should().BeFalse();
    }

    [Fact]
    public void AbsentPastGrace_RecordsFromFirstAbsentTick()
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0);

        var atGrace = _streaks.Observe(A, AdapterSessionReading.Absent, T0 + Grace);
        var next = _streaks.Observe(A, AdapterSessionReading.Absent, T0 + Grace + TimeSpan.FromSeconds(30));

        atGrace.Record.Should().BeTrue();
        atGrace.Since.Should().Be(T0);
        next.Record.Should().BeTrue("the record repeats on every tick while the absence holds");
        next.Since.Should().Be(T0);
    }

    [Theory]
    [InlineData(AdapterSessionReading.Unknown)]
    [InlineData(AdapterSessionReading.Present)]
    [InlineData(AdapterSessionReading.NotSessionInstance)]
    public void AnythingButAbsent_BreaksStreak(AdapterSessionReading breaker)
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0);
        _streaks.Observe(A, breaker, T0 + TimeSpan.FromSeconds(60));
        _streaks.Observe(A, AdapterSessionReading.Absent, T0 + TimeSpan.FromSeconds(90));

        _streaks.Observe(A, AdapterSessionReading.Absent, T0 + TimeSpan.FromSeconds(90) + Grace - TimeSpan.FromSeconds(1))
            .Record.Should().BeFalse("the grace counts from the second Absent, not the first");
        var recorded = _streaks.Observe(A, AdapterSessionReading.Absent, T0 + TimeSpan.FromSeconds(90) + Grace);
        recorded.Record.Should().BeTrue();
        recorded.Since.Should().Be(T0 + TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void UnknownBreaksStreak()
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0);
        _streaks.Observe(A, AdapterSessionReading.Unknown, T0 + Grace - TimeSpan.FromSeconds(30));

        _streaks.Observe(A, AdapterSessionReading.Absent, T0 + Grace).Record.Should().BeFalse();
    }

    [Fact]
    public void NotSessionInstance_None()
    {
        _streaks.Observe(A, AdapterSessionReading.NotSessionInstance, T0).Record.Should().BeFalse();
        _streaks.Observe(A, AdapterSessionReading.NotSessionInstance, T0 + Grace * 3).Record.Should().BeFalse();
    }

    [Fact]
    public void PresentAfterRecord_ThenSecondOutage_RecordsWithItsOwnStart()
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0);
        _streaks.Observe(A, AdapterSessionReading.Absent, T0 + Grace).Record.Should().BeTrue();
        var back = T0 + Grace + TimeSpan.FromSeconds(30);
        _streaks.Observe(A, AdapterSessionReading.Present, back).Record.Should().BeFalse();

        var secondStart = back + TimeSpan.FromSeconds(30);
        _streaks.Observe(A, AdapterSessionReading.Absent, secondStart).Record.Should().BeFalse();
        var second = _streaks.Observe(A, AdapterSessionReading.Absent, secondStart + Grace);

        second.Record.Should().BeTrue();
        second.Since.Should().Be(secondStart);
    }

    [Fact]
    public void InstanceMissingFromTick_Dropped()
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0);
        _streaks.Observe(B, AdapterSessionReading.Absent, T0);

        _streaks.Retain([B]);

        _streaks.Observe(A, AdapterSessionReading.Absent, T0 + Grace).Record.Should().BeFalse("A's streak starts again");
        _streaks.Observe(B, AdapterSessionReading.Absent, T0 + Grace).Record.Should().BeTrue("B was listed and keeps counting");
    }

    [Fact]
    public void FreshStreaks_CountFromFirstTick()
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0);
        var restarted = new SessionOutageStreaks(Grace);

        restarted.Observe(A, AdapterSessionReading.Absent, T0 + Grace).Record.Should().BeFalse();
        restarted.Observe(A, AdapterSessionReading.Absent, T0 + Grace * 2).Record.Should().BeTrue();
    }

    [Fact]
    public void Break_DropsOneInstanceOnly()
    {
        _streaks.Observe(A, AdapterSessionReading.Absent, T0);
        _streaks.Observe(B, AdapterSessionReading.Absent, T0);

        _streaks.Break(A);

        _streaks.Observe(A, AdapterSessionReading.Absent, T0 + Grace).Record.Should().BeFalse();
        _streaks.Observe(B, AdapterSessionReading.Absent, T0 + Grace).Record.Should().BeTrue();
    }
}
