using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WakeSourceDeliveryTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private static WorkflowParkedWait ParkedOn(Guid triggerId) => new(
        Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.WaitForTrigger,
        new HashSet<string>(StringComparer.Ordinal) { WorkflowDependencyKeys.TriggerIdPrefix + triggerId },
        DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_fire_hands_over_its_wakes_without_waiting_for_the_runs_they_resume()
    {
        var triggerId = Guid.NewGuid();
        var source = TestWakeSource.Over(ParkedOn(triggerId), ParkedOn(triggerId));

        var reached = 0;
        var walking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = source.Subscribe(async (_, _) =>
        {
            Interlocked.Increment(ref reached);
            await walking.Task;
        });

        var published = await source
            .WakeAndNameRunsWaitingForAsync(triggerId.ToString(), payload: null, CancellationToken.None)
            .WaitAsync(Patience);

        published.Should().HaveCount(2, "both parked runs were woken, and the count is of rows and not of subscribers");
        reached.Should().Be(2, "the wake reached the waker before the fire returned; only the run has not walked");

        walking.SetResult();
    }

    [Fact]
    public async Task A_wake_the_waker_refuses_does_not_cost_the_other_parked_runs_theirs()
    {
        var triggerId = Guid.NewGuid();
        var source = TestWakeSource.Over(ParkedOn(triggerId), ParkedOn(triggerId));

        var reached = 0;
        using var subscription = source.Subscribe((_, _) =>
        {
            Interlocked.Increment(ref reached);
            return Task.FromException(new InvalidOperationException("the waker fell over"));
        });

        var published = await source
            .WakeAndNameRunsWaitingForAsync(triggerId.ToString(), payload: null, CancellationToken.None)
            .WaitAsync(Patience);

        published.Should().HaveCount(2);
        reached.Should().Be(2, "a wake that failed must not take the rest of the page down with it");
    }

    [Fact]
    public async Task A_fire_nobody_listens_to_says_what_it_did_rather_than_what_becomes_of_the_run()
    {
        var triggerId = Guid.NewGuid();
        var warnings = new List<string>();
        var source = TestWakeSource.Over(new WarningLogger(warnings), ParkedOn(triggerId));

        var published = await source.WakeAndNameRunsWaitingForAsync(triggerId.ToString(), payload: null, CancellationToken.None);

        published.Should().BeEmpty();
        var warning = warnings.Should().ContainSingle().Subject;
        warning.Should().Contain("woke nobody");
        warning.Should().Contain("did not get this fire");
        warning.Should().NotContain("deadline");
    }

    [Fact]
    public async Task A_fire_without_a_matching_wait_does_not_build_wake_data()
    {
        var triggerId = Guid.NewGuid();
        var source = TestWakeSource.Over(ParkedOn(Guid.NewGuid()));
        using var subscription = source.Subscribe((_, _) => Task.CompletedTask);
        var builds = 0;

        var woken = await source.WakeAndNameRunsWaitingForAsync(triggerId.ToString(), () =>
        {
            builds++;
            return new Dictionary<string, object?>();
        }, CancellationToken.None);

        woken.Should().BeEmpty();
        builds.Should().Be(0);
    }

    [Fact]
    public void A_fire_whose_wake_failed_says_which_runs_missed_it_rather_than_what_becomes_of_them()
    {
        var warnings = new List<string>();
        var triggerId = Guid.NewGuid();

        ReeveWorkflowWakeSource.SayTheWakeFailed(new WarningLogger(warnings), new InvalidOperationException("scan"), triggerId);

        var warning = warnings.Should().ContainSingle().Subject;
        warning.Should().Contain(triggerId.ToString());
        warning.Should().Contain("a run it did not reach did not get this fire");
        warning.Should().NotContain("time out").And.NotContain("No wake went out");
    }

    [Fact]
    public async Task A_fire_reads_only_the_waits_keyed_on_its_trigger_page_by_page_until_the_cursor_returns_to_the_start()
    {
        var triggerId = Guid.NewGuid();
        var key = WorkflowDependencyKeys.TriggerIdPrefix + triggerId;
        var template = new WorkflowParkedWait(
            Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.WaitTemplate,
            new HashSet<string>(StringComparer.Ordinal) { key }, DateTimeOffset.UtcNow);
        var rows = new[] { ParkedOn(triggerId), template, ParkedOn(triggerId) };
        var store = new KeyedOnlyStore(rows);
        var source = new ReeveWorkflowWakeSource(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReeveWorkflowWakeSource>.Instance);
        using var subscription = source.Subscribe((_, _) => Task.CompletedTask);

        var woken = await source.WakeAndNameRunsWaitingForAsync(
            triggerId.ToString(), (IReadOnlyDictionary<string, object?>?)null, CancellationToken.None);

        woken.Should().Equal(rows[0].ExecutionLogId, rows[2].ExecutionLogId);
        store.Keys.Should().HaveCount(3).And.OnlyContain(read => read == key,
            "each page is one keyed read on the fired trigger, never a walk of every parked trigger wait");
    }

    private sealed class KeyedOnlyStore(IReadOnlyList<WorkflowParkedWait> rows) : IWorkflowSuspensionResumeStore
    {
        public List<string> Keys { get; } = [];

        public Task<WorkflowParkedWaitScan> ScanParkedWaitsByDependencyKeyAsync(
            string dependencyKey, WorkflowSuspensionScanCursor after, int limit, CancellationToken cancellationToken)
        {
            Keys.Add(dependencyKey);
            var from = after.AfterSuspensionId is { } last ? rows.ToList().FindIndex(row => row.SuspensionId == last) + 1 : 0;
            var row = rows[from];
            var next = from + 1 >= rows.Count
                ? WorkflowSuspensionScanCursor.Start
                : new WorkflowSuspensionScanCursor(0) { AfterSuspendedAtUtc = row.SuspendedAtUtc, AfterSuspensionId = row.SuspensionId };
            return Task.FromResult(new WorkflowParkedWaitScan([row], next));
        }

        public Task<WorkflowParkedWaitScan> ScanParkedWaitsAsync(
            WorkflowSuspensionScanCursor after, int limit, IReadOnlyCollection<WorkflowSuspensionKind>? kinds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("a trigger wake reads through the keyed scan only");

        public Task<WorkflowSuspensionScan> ScanAsync(int afterPosition, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ResumeContext?> TryResolveAsync(
            Guid suspensionId, WorkflowSuspensionStatus status, string outcomeJson, DateTimeOffset resolvedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ReleaseAsync(
            Guid suspensionId, WorkflowSuspensionStatus takenAs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class WarningLogger(List<string> sink) : ILogger<ReeveWorkflowWakeSource>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) sink.Add(formatter(state, exception));
        }
    }
}
