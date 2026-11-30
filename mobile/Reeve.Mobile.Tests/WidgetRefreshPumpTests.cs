using System.Reflection;
using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class WidgetRefreshPumpTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 22, 21, 2, 0, TimeSpan.Zero);

    private sealed class RecordingUpdater(string name, bool throws = false) : IWidgetUpdater
    {
        public int Refreshes { get; private set; }

        public string Name { get; } = name;

        public Task RefreshAsync()
        {
            Refreshes++;
            return throws ? Task.FromException(new InvalidOperationException($"{Name} exploded")) : Task.CompletedTask;
        }
    }

    private sealed class QueueingDispatcher : IMainThreadDispatcher
    {
        private readonly List<Action> queued = [];

        public int PostCount { get; private set; }

        public void Post(Action action)
        {
            PostCount++;
            queued.Add(action);
        }

        public int Drain()
        {
            var pending = queued.ToArray();
            queued.Clear();
            foreach (var action in pending)
            {
                action();
            }

            return pending.Length;
        }
    }

    private static TimeProvider Clock() => new FixedClock(Now);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void The_pump_schedules_at_the_single_named_interval()
    {
        WidgetRefreshPump.Interval.Should().Be(WidgetRefresh.WidgetRefreshInterval);
        WidgetRefreshPump.Interval.TotalMinutes.Should().Be(15, "the WorkManager periodic floor");
    }

    [Fact]
    public void The_pump_does_not_own_the_arm_cancel_contract_the_coordinator_owns()
    {
        var pumpMembers = typeof(WidgetRefreshPump)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Select(m => m.Name)
            .ToArray();

        pumpMembers.Should().NotContain(
            ["ScheduleAsync", "CancelAsync", "IsScheduled"],
            "SessionSurfaceCoordinator is the single owner of arming/cancelling the periodic widget worker — it " +
            "is the only type the app drives those transitions from. A parallel triple here is dead in production " +
            "and its IsScheduled is a lie for any consumer that binds it.");

        typeof(WidgetRefreshPump)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .Should().NotContain(
                typeof(IWidgetRefreshScheduler),
                "the pump has no reason to hold the scheduler seam once it no longer arms or cancels anything; " +
                "taking it back would be the first step toward a second owner.");
    }

    [Fact]
    public async Task A_tick_refreshes_every_registered_widget()
    {
        var favourites = new RecordingUpdater("favourites");
        var presence = new RecordingUpdater("presence");
        var dispatcher = new QueueingDispatcher();
        var pump = new WidgetRefreshPump(
            updaters: [favourites, presence], dispatcher, timeProvider: Clock());

        await pump.OnTickAsync();
        dispatcher.Drain();

        favourites.Refreshes.Should().Be(1);
        presence.Refreshes.Should().Be(1, "the app ships two widgets and one tick re-renders both");
    }

    [Fact]
    public async Task One_throwing_widget_does_not_stop_the_others()
    {
        var log = new List<string>();
        var broken = new RecordingUpdater("favourites", throws: true);
        var healthy = new RecordingUpdater("presence");
        var pump = new WidgetRefreshPump(
            updaters: [broken, healthy], dispatcher: null, log: log.Add, timeProvider: Clock());

        var tick = async () => await pump.OnTickAsync();

        await tick.Should().NotThrowAsync();
        healthy.Refreshes.Should().Be(1, "a fan-out that aborts on the first failure loses the second widget");
        log.Should().Contain(entry => entry.Contains("favourites exploded"));
    }

    [Fact]
    public async Task A_tick_with_no_registered_widget_is_a_logged_no_op()
    {
        var log = new List<string>();
        var pump = new WidgetRefreshPump(updaters: [], log: log.Add, timeProvider: Clock());

        var tick = async () => await pump.OnTickAsync();

        await tick.Should().NotThrowAsync();
        log.Should().Contain(entry => entry.Contains("no IWidgetUpdater registered"));
    }

    [Fact]
    public async Task Bound_state_and_the_tick_event_are_marshalled_through_the_main_thread_dispatcher()
    {
        var updater = new RecordingUpdater("favourites");
        var dispatcher = new QueueingDispatcher();
        var pump = new WidgetRefreshPump(
            updaters: [updater], dispatcher, timeProvider: Clock());

        var ticks = new List<DateTimeOffset>();
        pump.Ticked += (_, e) => ticks.Add(e.TickedAtUtc);

        await pump.OnTickAsync();

        updater.Refreshes.Should().Be(1);
        ticks.Should().BeEmpty("raising Ticked on the worker thread is exactly the cross-thread crash to avoid");
        pump.LastTickedAtUtc.Should().BeNull();
        dispatcher.PostCount.Should().Be(1, "one tick marshals once, not once per widget");

        dispatcher.Drain();

        ticks.Should().Equal(Now);
        pump.LastTickedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task A_missing_dispatcher_still_refreshes_and_says_so()
    {
        var log = new List<string>();
        var updater = new RecordingUpdater("favourites");
        var pump = new WidgetRefreshPump(
            updaters: [updater], dispatcher: null, log: log.Add, timeProvider: Clock());

        await pump.OnTickAsync();

        updater.Refreshes.Should().Be(1);
        pump.LastTickedAtUtc.Should().Be(Now);
        log.Should().Contain(entry => entry.Contains("IMainThreadDispatcher"));
    }
}
