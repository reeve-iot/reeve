using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Clock;

public sealed class AutomationClockTests : IDisposable
{
    private const string AtSeven = """{"cronExpression":"0 7 * * *"}""";
    private const string AtEight = """{"cronExpression":"0 8 * * *"}""";

    private static readonly DateTimeOffset Seven = new(2026, 5, 4, 7, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LongAgo = Seven.AddDays(-30);

    private readonly FakeTimeProvider time = new(Seven);
    private readonly StoredTriggers stored = new();
    private readonly RecordedFires fires = new();
    private readonly InMemoryAlertStore alerts = new();
    private readonly HomeConfigProvider home = HomeConfigs.Provider();
    private readonly ServiceProvider services;
    private readonly AutomationClock clock;
    private ClockTick last = ClockTick.NotRead;

    public AutomationClockTests()
    {
        var facts = Substitute.For<ITriggerArmAlertFacts>();
        facts.ReadAutomationNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<Guid>>().ToDictionary(id => id, _ => "Porch light"));
        var systemClock = Substitute.For<ISystemClock>();
        systemClock.UtcNow.Returns(_ => time.GetUtcNow());
        services = new ServiceCollection()
            .AddSingleton<IAlertRegistry>(alerts)
            .AddSingleton(new TriggerArmAlerts(facts, alerts, alerts, systemClock, NullLogger<TriggerArmAlerts>.Instance))
            .BuildServiceProvider();
        clock = new AutomationClock(
            stored, stored, fires, new ClockAlerts(services.GetRequiredService<IServiceScopeFactory>(), time, NullLogger<ClockAlerts>.Instance), home, time,
            NullLogger<AutomationClock>.Instance);
        home.Install(new HomeConfig("Home", 52.23, 21.01, 100, "Europe/Warsaw", null, null));
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task A_due_schedule_starts_its_automation_once_at_the_time_it_was_planned_for()
    {
        var trigger = stored.Add("Cron", """{"cronExpression":"0 9 * * *"}""", mark: Seven.AddDays(-1));
        time.Advance(TimeSpan.FromSeconds(3));

        await TickAsync();
        await TickAsync();

        var fire = fires.Fired.Should().ContainSingle().Subject;
        fire.TriggerId.Should().Be(trigger.Id);
        fire.AutomationId.Should().Be(trigger.AutomationId);
        fire.OccurredAtUtc.Should().Be(Seven, "nine o'clock in the home's time zone is seven o'clock in UTC");
        OpenAlerts(ClockAlerts.MissedKind).Should().BeEmpty();
    }

    [Fact]
    public async Task A_schedule_that_another_activation_has_handled_starts_nothing()
    {
        home.Install(UtcHome());
        stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));
        stored.RefuseMarks = true;

        await TickAsync();

        fires.Fired.Should().BeEmpty();
        OpenAlerts(ClockAlerts.MissedKind).Should().BeEmpty();
    }

    [Fact]
    public async Task A_database_that_is_back_within_ten_minutes_lets_the_schedule_run_once()
    {
        home.Install(UtcHome());
        stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));
        last = last with { Triggers = await stored.ReadEnabledAsync(CancellationToken.None) };
        stored.IsAway = true;

        var whileAway = await TickAsync();
        time.Advance(TimeSpan.FromMinutes(8));
        stored.IsAway = false;
        await TickAsync();
        await TickAsync();

        whileAway.Pause.Should().BeLessThanOrEqualTo(AutomationClock.LongestPause);
        fires.Fired.Should().ContainSingle().Which.OccurredAtUtc.Should().Be(Seven);
        OpenAlerts(ClockAlerts.MissedKind).Should().BeEmpty();
    }

    [Fact]
    public async Task A_schedule_missed_by_more_than_ten_minutes_is_reported_once_and_does_not_run()
    {
        var trigger = stored.Add("Cron", """{"cronExpression":"0 9 * * *"}""", mark: Seven.AddDays(-1));
        time.Advance(TimeSpan.FromMinutes(11));

        await TickAsync();
        await TickAsync();

        fires.Fired.Should().BeEmpty();
        alerts.Requests.Where(request => request.Fingerprint.Kind == ClockAlerts.MissedKind).Should().ContainSingle();
        var alert = OpenAlerts(ClockAlerts.MissedKind).Should().ContainSingle().Subject;
        alert.Parameters["automationId"].Should().Be(trigger.AutomationId.ToString("D"));
        alert.Payload.Message.Should().Contain("Porch light").And.Contain("2026-05-04 09:00");
    }

    [Fact]
    public async Task A_start_that_fails_is_reported_as_missed()
    {
        home.Install(UtcHome());
        stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));
        fires.Failure = new InvalidOperationException("the database is away");

        await TickAsync();

        OpenAlerts(ClockAlerts.MissedKind).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_that_does_not_answer_is_given_up_after_its_limit_and_reported_as_missed()
    {
        home.Install(UtcHome());
        stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));
        fires.NeverAnswers = true;

        var tick = TickAsync();
        await fires.Asked.Task.WaitAsync(TestContext.Current.CancellationToken);
        time.Advance(AutomationClock.StartLimit);
        await tick.WaitAsync(TestContext.Current.CancellationToken);

        OpenAlerts(ClockAlerts.MissedKind).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_that_fails_leaves_the_schedules_beside_it_alone()
    {
        home.Install(UtcHome());
        var failing = stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));
        var sound = stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));
        fires.Failure = new InvalidOperationException("no such workflow");
        fires.FailsFor = failing.Id;

        await TickAsync();

        fires.Fired.Should().ContainSingle(fire => fire.TriggerId == sound.Id);
    }

    [Fact]
    public async Task An_automation_that_was_edited_after_the_occurrence_does_not_run_for_it()
    {
        home.Install(UtcHome());
        stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1), updated: Seven.AddMinutes(2));
        time.Advance(TimeSpan.FromMinutes(3));

        await TickAsync();

        fires.Fired.Should().BeEmpty();
        OpenAlerts(ClockAlerts.MissedKind).Should().BeEmpty();
    }

    [Fact]
    public async Task The_clock_pauses_until_the_nearest_schedule_and_never_longer_than_a_minute()
    {
        home.Install(UtcHome());
        time.Advance(TimeSpan.FromSeconds(20));
        (await TickAsync()).Pause.Should().Be(AutomationClock.LongestPause);

        stored.Add("Cron", AtSeven, mark: Seven);
        (await TickAsync()).Pause.Should().Be(AutomationClock.LongestPause);

        stored.Add("Cron", """{"cronExpression":"* * * * *"}""", mark: Seven);
        (await TickAsync()).Pause.Should().Be(TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task Without_home_settings_nothing_runs_and_the_clock_asks_again_soon()
    {
        var waiting = new AutomationClock(
            stored, stored, fires, new ClockAlerts(Substitute.For<IServiceScopeFactory>(), time, NullLogger<ClockAlerts>.Instance),
            HomeConfigs.Provider(), time, NullLogger<AutomationClock>.Instance);
        stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));

        var tick = await waiting.TickAsync(ClockTick.NotRead, TestContext.Current.CancellationToken);

        tick.Pause.Should().Be(AutomationClock.PauseWithoutHome);
        tick.IsCurrent.Should().BeFalse();
        fires.Fired.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sun_trigger_misses_nothing_while_the_home_has_no_location_and_runs_once_it_has_one()
    {
        var warsaw = home.Current!;
        home.Install(warsaw with { Latitude = null, Longitude = null });
        stored.Add("Sun", """{"event":"Sunset"}""", mark: null);

        await TickAsync();
        home.Install(warsaw);
        await TickAsync();

        fires.Fired.Should().BeEmpty();
        OpenAlerts(ClockAlerts.MissedKind).Should().BeEmpty();

        await TickUntilAsync(Seven.AddDays(1));

        fires.Fired.Should().ContainSingle();
        OpenAlerts(ClockAlerts.MissedKind).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_time_zone_is_read_as_utc()
    {
        home.Install(UtcHome() with { TimeZoneId = "Nowhere/Land" });
        stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));

        await TickAsync();

        fires.Fired.Should().ContainSingle();
    }

    [Theory]
    [InlineData("acme.trigger", "{}", "trigger type 'acme.trigger' does not exist")]
    [InlineData("Cron", """{"cronExpression":"every morning"}""", "'Cron': ")]
    [InlineData("StateChange", "{}", "'StateChange': ")]
    public async Task A_trigger_that_can_never_fire_keeps_an_alert_until_it_is_corrected(string type, string configuration, string reason)
    {
        var faulty = stored.Add(type, configuration, mark: null);
        stored.Add("Webhook", "{}", mark: null);

        await TickAsync();
        OpenAlerts(TriggerArmAlerts.Kind).Should().ContainSingle().Which.Payload.Message.Should().Contain(reason);

        stored.Remove(faulty);
        await TickAsync();
        OpenAlerts(TriggerArmAlerts.Kind).Should().BeEmpty();
    }

    [Fact]
    public async Task Triggers_that_could_not_be_read_leave_the_alerts_as_they_are()
    {
        stored.Add("acme.trigger", "{}", mark: null);
        await TickAsync();
        last = ClockTick.NotRead;
        stored.IsAway = true;

        await TickAsync();

        OpenAlerts(TriggerArmAlerts.Kind).Should().ContainSingle();
    }

    [Fact]
    public async Task Schedules_that_are_not_due_are_read_once()
    {
        home.Install(UtcHome());
        stored.Add("Cron", AtSeven, mark: Seven);
        stored.Add("StateChange", "{}", mark: null);

        await TickUntilAsync(Seven.AddHours(3));

        stored.Reads.Should().Be(1);
        alerts.OpenReads.Should().Be(1);
    }

    [Fact]
    public async Task A_schedule_is_read_before_and_after_its_run()
    {
        home.Install(UtcHome());
        stored.Add("Cron", AtEight, mark: Seven);

        await TickUntilAsync(Seven.AddHours(3));

        fires.Fired.Should().ContainSingle();
        stored.Reads.Should().Be(3);
    }

    [Fact]
    public async Task A_schedule_that_another_activation_ran_meanwhile_is_not_reported_as_missed()
    {
        home.Install(UtcHome());
        var trigger = stored.Add("Cron", AtEight, mark: Seven);
        await TickAsync();
        await stored.TryAdvanceAsync(trigger.Id, Seven.AddHours(1), CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(75));

        await TickAsync();

        fires.Fired.Should().BeEmpty();
        OpenAlerts(ClockAlerts.MissedKind).Should().BeEmpty();
    }

    [Fact]
    public async Task A_schedule_that_was_removed_before_the_clock_heard_of_it_does_not_run()
    {
        home.Install(UtcHome());
        var trigger = stored.Add("Cron", AtEight, mark: Seven);
        await TickAsync();
        stored.Remove(trigger);
        stored.TakeChange();
        time.Advance(TimeSpan.FromHours(1));

        await TickAsync();

        fires.Fired.Should().BeEmpty();
    }

    [Fact]
    public async Task Schedules_that_could_not_be_read_are_read_again()
    {
        home.Install(UtcHome());
        stored.IsAway = true;
        await TickAsync();
        var trigger = stored.Add("Cron", AtSeven, mark: Seven.AddDays(-1));
        stored.TakeChange();
        stored.IsAway = false;

        await TickAsync();

        fires.Fired.Should().ContainSingle(fire => fire.TriggerId == trigger.Id);
    }

    [Fact]
    public async Task An_alert_about_a_faulty_trigger_that_could_not_be_raised_is_raised_at_the_next_tick()
    {
        stored.Add("acme.trigger", "{}", mark: null);
        alerts.RaiseFailure = new InvalidOperationException("the database is away");
        await TickAsync();
        alerts.RaiseFailure = null;

        await TickAsync();

        OpenAlerts(TriggerArmAlerts.Kind).Should().ContainSingle();
    }

    private static HomeConfig UtcHome() => new("Home", null, null, 100, "UTC", null, null);

    private async Task<ClockTick> TickAsync()
    {
        last = await clock.TickAsync(stored.TakeChange() ? last with { IsCurrent = false } : last, TestContext.Current.CancellationToken);
        return last;
    }

    private async Task TickUntilAsync(DateTimeOffset end)
    {
        while (time.GetUtcNow() < end)
        {
            var tick = await TickAsync();
            time.Advance(tick.Pause);
        }
    }

    private List<AlertRecord> OpenAlerts(string kind) =>
        [.. alerts.Rows.Where(row => row.Kind == kind && row.State == AlertState.Open)];

    private sealed class StoredTriggers : IClockTriggerReader, ITriggerMarks
    {
        private readonly List<ClockTrigger> rows = [];
        private readonly Lock gate = new();
        private bool changed;

        public int Reads { get; private set; }

        public bool IsAway { get; set; }

        public bool RefuseMarks { get; set; }

        public ClockTrigger Add(string type, string configuration, DateTimeOffset? mark, DateTimeOffset? updated = null)
        {
            var row = new ClockTrigger(
                Guid.NewGuid(), Guid.NewGuid(), "Porch light", type, configuration, LongAgo, updated ?? LongAgo, mark);
            rows.Add(row);
            changed = true;
            return row;
        }

        public void Remove(ClockTrigger trigger)
        {
            rows.RemoveAll(row => row.Id == trigger.Id);
            changed = true;
        }

        public bool TakeChange()
        {
            var taken = changed;
            changed = false;
            return taken;
        }

        public Task<IReadOnlyList<ClockTrigger>> ReadEnabledAsync(CancellationToken cancellationToken)
        {
            ThrowIfAway();
            lock (gate)
            {
                Reads++;
                return Task.FromResult<IReadOnlyList<ClockTrigger>>([.. rows]);
            }
        }

        public Task<bool> TryAdvanceAsync(Guid triggerId, DateTimeOffset handledUpToUtc, CancellationToken cancellationToken)
        {
            ThrowIfAway();
            lock (gate)
            {
                var index = rows.FindIndex(row => row.Id == triggerId);
                if (RefuseMarks || rows[index].Mark >= handledUpToUtc)
                {
                    return Task.FromResult(false);
                }

                rows[index] = rows[index] with { Mark = handledUpToUtc };
                return Task.FromResult(true);
            }
        }

        public Task<bool> TryTakeIntervalAsync(Guid triggerId, string subject, TimeSpan interval, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private void ThrowIfAway()
        {
            if (IsAway)
            {
                throw new InvalidOperationException("the database is away");
            }
        }
    }

    private sealed class RecordedFires : IAutomationFires
    {
        private readonly List<AutomationFire> fired = [];
        private readonly Lock gate = new();

        public Exception? Failure { get; set; }

        public Guid? FailsFor { get; set; }

        public bool NeverAnswers { get; set; }

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<AutomationFire> Fired
        {
            get
            {
                lock (gate)
                {
                    return [.. fired];
                }
            }
        }

        public void Enqueue(AutomationFire fire) => throw new NotSupportedException();

        public async Task<AutomationFireResult> FireAsync(AutomationFire fire, CancellationToken cancellationToken)
        {
            Asked.TrySetResult();
            if (NeverAnswers)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Failure is not null && (FailsFor is null || FailsFor == fire.TriggerId))
            {
                throw Failure;
            }

            lock (gate)
            {
                fired.Add(fire);
            }

            return AutomationFireResult.Started;
        }
    }
}
