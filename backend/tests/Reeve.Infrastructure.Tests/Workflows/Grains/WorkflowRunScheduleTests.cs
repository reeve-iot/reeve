#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunScheduleTests
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Reminded = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly Alarms alarms = new();

    private WorkflowRunSchedule Schedule() => new(alarms, clock, Retry, Reminded);

    [Fact]
    public async Task The_backstop_is_registered_and_unregistered_once_however_often_it_is_asked_for()
    {
        var schedule = Schedule();

        await schedule.SetBackstopAsync(true, CancellationToken.None);
        await schedule.SetBackstopAsync(true, CancellationToken.None);
        await schedule.SetBackstopAsync(false, CancellationToken.None);
        await schedule.SetBackstopAsync(false, CancellationToken.None);

        alarms.Calls.Should().Equal("register backstop 00:01:00 00:01:00", "unregister backstop");
    }

    [Fact]
    public async Task A_disarm_of_a_backstop_of_unknown_state_looks_it_up_and_removes_it()
    {
        await Schedule().SetBackstopAsync(false, CancellationToken.None);

        alarms.Calls.Should().Equal("unregister backstop");
    }

    [Fact]
    public async Task A_durable_wake_is_a_reminder_due_after_the_time_left_on_the_workflow_clock_and_clears_the_timer()
    {
        await Schedule().SetWakeAsync(new MachineWake(clock.GetUtcNow() + TimeSpan.FromHours(3), Durable: true), CancellationToken.None);

        alarms.Calls.Should().Equal("register wake 03:00:00 00:01:00", "clear timer");
    }

    [Fact]
    public async Task A_volatile_wake_is_a_timer_and_removes_a_reminder_of_unknown_state_only_once()
    {
        var schedule = Schedule();

        await schedule.SetWakeAsync(new MachineWake(clock.GetUtcNow() + TimeSpan.FromSeconds(5), Durable: false), CancellationToken.None);
        await schedule.SetWakeAsync(new MachineWake(clock.GetUtcNow() + TimeSpan.FromSeconds(9), Durable: false), CancellationToken.None);

        alarms.Calls.Should().Equal("timer 00:00:05 00:00:10", "unregister wake", "timer 00:00:09 00:00:10");
    }

    [Fact]
    public async Task A_volatile_wake_after_a_durable_one_removes_the_reminder_and_clearing_removes_both()
    {
        var schedule = Schedule();
        await schedule.SetWakeAsync(new MachineWake(clock.GetUtcNow() + TimeSpan.FromSeconds(5), Durable: true), CancellationToken.None);
        alarms.Calls.Clear();

        await schedule.SetWakeAsync(new MachineWake(clock.GetUtcNow() + TimeSpan.FromSeconds(5), Durable: false), CancellationToken.None);
        await schedule.SetWakeAsync(null, CancellationToken.None);

        alarms.Calls.Should().Equal("timer 00:00:05 00:00:10", "unregister wake", "clear timer");
    }

    [Fact]
    public async Task Clearing_a_wake_of_unknown_state_clears_the_timer_and_removes_the_reminder()
    {
        await Schedule().SetWakeAsync(null, CancellationToken.None);

        alarms.Calls.Should().Equal("clear timer", "unregister wake");
    }

    [Theory]
    [InlineData(-5, true, "register wake 00:00:00 00:01:00")]
    [InlineData(-5, false, "timer 00:00:00 00:00:10")]
    [InlineData(100 * 86_400, false, "timer 1.00:00:00 00:00:10")]
    [InlineData(100 * 86_400, true, "register wake 30.00:00:00 00:01:00")]
    public async Task A_due_time_is_never_negative_and_is_capped(int secondsAhead, bool durable, string expected)
    {
        await Schedule().SetWakeAsync(new MachineWake(clock.GetUtcNow() + TimeSpan.FromSeconds(secondsAhead), durable), CancellationToken.None);

        alarms.Calls.Should().Contain(expected);
    }

    [Fact]
    public async Task A_refused_registration_reaches_the_caller_and_is_tried_again()
    {
        var schedule = Schedule();
        alarms.Refuse = true;

        var arm = async () => await schedule.SetBackstopAsync(true, CancellationToken.None);
        await arm.Should().ThrowAsync<InvalidOperationException>();
        alarms.Refuse = false;
        await schedule.SetBackstopAsync(true, CancellationToken.None);

        alarms.Calls.Should().Equal("register backstop 00:01:00 00:01:00");
    }

    private sealed class Alarms : IWorkflowRunAlarms
    {
        public List<string> Calls { get; } = [];

        public bool Refuse { get; set; }

        public Task RegisterReminderAsync(string name, TimeSpan due, TimeSpan period) => Record($"register {name} {due} {period}");

        public Task UnregisterReminderAsync(string name) => Record($"unregister {name}");

        public void SetTimer(TimeSpan due, TimeSpan period) => Calls.Add($"timer {due} {period}");

        public void ClearTimer() => Calls.Add("clear timer");

        private Task Record(string call)
        {
            if (Refuse)
            {
                return Task.FromException(new InvalidOperationException("the store is down"));
            }

            Calls.Add(call);
            return Task.CompletedTask;
        }
    }
}
