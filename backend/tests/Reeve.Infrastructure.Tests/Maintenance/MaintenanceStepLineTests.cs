using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Xunit;

namespace Reeve.Infrastructure.Tests.Maintenance;

public sealed class MaintenanceStepLineTests : IAsyncDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromHours(6);

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly CancellationTokenSource stopping = new();
    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();
    private readonly List<TimeSpan> armed = [];
    private readonly ScriptedStep step = new();
    private readonly ServiceProvider services;

    public MaintenanceStepLineTests()
    {
        services = new ServiceCollection()
            .AddSingleton(step)
            .AddSingleton(alerts)
            .AddSingleton(Substitute.For<IOpenAlertReader>())
            .AddSingleton<TimeProvider>(time)
            .AddScoped<MaintenanceStepAlert>()
            .BuildServiceProvider();
    }

    [Fact]
    public async Task A_finished_run_records_its_success_and_is_due_again_after_the_period()
    {
        var line = Line();
        step.Returns(new StepOutcome.Done("3 rows"));

        var run = await line.RunFreshAsync();

        run.Should().Be(new StepRun.Completed("3 rows"));
        armed.Should().Equal(TimeSpan.Zero, Period);
        line.Status.Should().Be(new StepStatus("tidy", time.GetUtcNow(), null, null, false, time.GetUtcNow() + Period));
    }

    [Fact]
    public async Task A_run_that_left_work_behind_is_due_again_after_a_minute()
    {
        var line = Line();
        step.Returns(new StepOutcome.MoreToDo());

        await line.RunDueAsync();

        armed.Should().Equal(TimeSpan.Zero, TimeSpan.FromMinutes(1));
        line.Status.LastSuccess.Should().Be(time.GetUtcNow());
    }

    [Theory]
    [InlineData(360, 5)]
    [InlineData(1, 1)]
    public async Task A_failed_run_is_repeated_after_five_minutes_or_the_shorter_period(int periodMinutes, int retryMinutes)
    {
        var line = Line(TimeSpan.FromMinutes(periodMinutes));
        step.Throws(new InvalidOperationException("no space left"));

        var run = await line.RunFreshAsync();

        run.Should().Be(new StepRun.Failed("no space left"));
        armed.Should().Equal(TimeSpan.Zero, TimeSpan.FromMinutes(retryMinutes));
        line.Status.LastError.Should().Be("no space left");
        line.Status.FailingSince.Should().Be(time.GetUtcNow());
        line.Status.LastSuccess.Should().BeNull();
    }

    [Fact]
    public async Task A_step_without_a_period_waits_until_it_is_asked_again()
    {
        var line = LineWithoutPeriod();
        step.Returns(new StepOutcome.Done(NextIn: TimeSpan.FromMinutes(20)));
        await line.RunDueAsync();
        step.Returns(new StepOutcome.Done());

        await line.RunFreshAsync();

        armed.Should().Equal(TimeSpan.Zero, TimeSpan.FromMinutes(20), Timeout.InfiniteTimeSpan);
        line.Status.NextDue.Should().BeNull();
    }

    [Theory]
    [InlineData(20 * 60, 20 * 60)]
    [InlineData(0, 1)]
    [InlineData(-30, 1)]
    public async Task A_step_that_names_its_next_run_is_due_then_but_not_at_once(int nextInSeconds, int dueInSeconds)
    {
        var line = LineWithoutPeriod();
        step.Returns(new StepOutcome.Done(NextIn: TimeSpan.FromSeconds(nextInSeconds)));

        await line.RunDueAsync();

        armed.Should().Equal(TimeSpan.Zero, TimeSpan.FromSeconds(dueInSeconds));
        line.Status.NextDue.Should().Be(time.GetUtcNow() + TimeSpan.FromSeconds(dueInSeconds));
    }

    [Fact]
    public async Task A_failed_step_without_a_period_is_repeated_after_a_minute()
    {
        var line = LineWithoutPeriod();
        step.Throws(new InvalidOperationException("the database is away"));

        await line.RunDueAsync();

        armed.Should().Equal(TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_press_during_a_run_answers_with_a_run_that_started_after_it()
    {
        var line = Line();
        var first = step.Holds();
        var scheduled = line.RunDueAsync();
        await first.Started;

        var pressed = line.RunFreshAsync();
        var pressedAgain = line.RunFreshAsync();
        step.Returns(new StepOutcome.Done("second"));
        first.Finish(new StepOutcome.Done("first"));

        await scheduled;
        (await pressed).Should().Be(new StepRun.Completed("second"));
        (await pressedAgain).Should().Be(new StepRun.Completed("second"));
        step.Runs.Should().Be(2);
    }

    [Fact]
    public async Task A_due_timer_during_a_run_starts_no_second_run()
    {
        var line = Line();
        var held = step.Holds();
        var pressed = line.RunFreshAsync();
        await held.Started;

        await line.RunDueAsync();
        held.Finish(new StepOutcome.Done());
        await pressed;

        step.Runs.Should().Be(1);
    }

    [Fact]
    public async Task A_step_over_its_time_limit_counts_as_failed()
    {
        var line = Line(limit: TimeSpan.FromMinutes(2));
        var held = step.Holds();
        var run = line.RunFreshAsync();
        await held.Started;

        time.Advance(TimeSpan.FromMinutes(2));

        (await run).Should().Be(new StepRun.Failed("It did not finish within 00:02:00."));
        line.Status.LastError.Should().Be("It did not finish within 00:02:00.");
    }

    [Fact]
    public async Task A_run_cancelled_by_the_stop_of_the_backend_is_no_error_of_the_step()
    {
        var line = Line();
        var held = step.Holds();
        var run = line.RunFreshAsync();
        await held.Started;

        await stopping.CancelAsync();

        (await run).Should().BeOfType<StepRun.Failed>();
        line.Status.LastError.Should().BeNull();
        line.Status.FailingSince.Should().BeNull();
        armed.Should().Equal(TimeSpan.Zero);
    }

    [Fact]
    public async Task An_hour_of_failures_raises_one_alert_and_the_next_success_clears_it()
    {
        var line = Line();
        step.Returns(new StepOutcome.Done());
        await line.RunDueAsync();
        alerts.ClearReceivedCalls();

        step.Throws(new InvalidOperationException("no space left"));
        await line.RunDueAsync();
        time.Advance(TimeSpan.FromMinutes(59));
        await line.RunDueAsync();
        alerts.ReceivedCalls().Should().BeEmpty();

        time.Advance(TimeSpan.FromMinutes(1));
        await line.RunDueAsync();
        time.Advance(TimeSpan.FromMinutes(5));
        await line.RunDueAsync();
        await alerts.Received(1).RaiseAsync(
            Arg.Is<AlertRaiseRequest>(raised => raised.Fingerprint.Kind == "background.step_failing"
                && raised.Fingerprint.Parameters["step"] == "tidy"
                && raised.Payload.Message.Contains("no space left")),
            cancellationToken: Arg.Any<CancellationToken>());

        step.Returns(new StepOutcome.Done());
        await line.RunDueAsync();
        await line.RunDueAsync();
        await alerts.Received(1).ClearAsync(Arg.Any<string>(), time.GetUtcNow(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_that_could_not_be_raised_is_raised_by_the_next_failed_run()
    {
        var line = Line();
        step.Throws(new InvalidOperationException("no space left"));
        alerts.RaiseAsync(default!, default, default).ReturnsForAnyArgs(
            Task.FromException(new InvalidOperationException("the database is away")), Task.CompletedTask);
        await line.RunDueAsync();
        time.Advance(MaintenanceStepLine.AlertAfter);

        await line.RunDueAsync();
        await line.RunDueAsync();
        await line.RunDueAsync();

        await alerts.ReceivedWithAnyArgs(2).RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task The_first_success_after_a_move_clears_an_alert_an_earlier_activation_left_open()
    {
        var line = Line();
        step.Returns(new StepOutcome.Done());

        await line.RunDueAsync();

        await alerts.ReceivedWithAnyArgs(1).ClearAsync(default!, default, default, default);
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Dispose();
        await services.DisposeAsync();
    }

    private MaintenanceStepLine Line(TimeSpan? period = null, TimeSpan? limit = null) =>
        Line(new MaintenanceStepDefinition("tidy", period ?? Period, limit, typeof(ScriptedStep)));

    private MaintenanceStepLine LineWithoutPeriod() =>
        Line(new MaintenanceStepDefinition("tidy", Period: null, TimeLimit: null, typeof(ScriptedStep)));

    private MaintenanceStepLine Line(MaintenanceStepDefinition definition)
    {
        var line = new MaintenanceStepLine(
            definition,
            new Scopes(services),
            time,
            stopping.Token,
            NullLogger.Instance);
        line.Start(TimeSpan.Zero, armed.Add);
        return line;
    }

    private sealed class Scopes(IServiceProvider services) : IApplicationScopes
    {
        public AsyncServiceScope Open() => services.CreateAsyncScope();
    }

    private sealed class ScriptedStep : IMaintenanceStep
    {
        private Func<CancellationToken, Task<StepOutcome>> script = _ => Task.FromResult<StepOutcome>(new StepOutcome.Done());
        private int runs;

        public int Runs => runs;

        public void Returns(StepOutcome outcome) => script = _ => Task.FromResult(outcome);

        public void Throws(Exception exception) => script = _ => Task.FromException<StepOutcome>(exception);

        public HeldRun Holds()
        {
            var held = new HeldRun();
            script = held.RunAsync;
            return held;
        }

        public Task<StepOutcome> RunAsync(CancellationToken stop)
        {
            Interlocked.Increment(ref runs);
            return script(stop);
        }
    }

    private sealed class HeldRun
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<StepOutcome> outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => started.Task;

        public void Finish(StepOutcome result) => outcome.SetResult(result);

        public Task<StepOutcome> RunAsync(CancellationToken stop)
        {
            started.SetResult();
            return outcome.Task.WaitAsync(stop);
        }
    }
}
