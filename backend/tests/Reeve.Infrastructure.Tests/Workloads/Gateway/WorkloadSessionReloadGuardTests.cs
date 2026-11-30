using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class WorkloadSessionReloadGuardTests
{
    private static readonly Guid PluginInstance = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkloadA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid WorkloadB = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Every_workload_of_the_plugin_is_fenced_for_the_length_of_the_bracket()
    {
        var harness = new Harness([WorkloadA, WorkloadB]);

        var bracket = await harness.Guard.BeginAsync(PluginInstance, default);

        harness.Fence.IsFenced(WorkloadA, out var reason).Should().BeTrue();
        harness.Fence.IsFenced(WorkloadB, out _).Should().BeTrue();
        reason.Should().Contain(PluginInstance.ToString());

        await bracket.DisposeAsync();

        harness.Fence.IsFenced(WorkloadA, out _).Should().BeFalse();
        harness.Fence.IsFenced(WorkloadB, out _).Should().BeFalse();
    }

    [Fact]
    public async Task The_fence_goes_up_before_anything_is_evacuated()
    {
        var harness = new Harness([WorkloadA, WorkloadB]);
        var fencedWhenEvacuated = new List<bool>();
        harness.Evacuator.OnEvacuate = workload => fencedWhenEvacuated.Add(harness.Fence.IsFenced(workload, out _));

        await using var bracket = await harness.Guard.BeginAsync(PluginInstance, default);

        fencedWhenEvacuated.Should().Equal([true, true]);
        harness.Evacuated.Should().Equal([WorkloadA, WorkloadB]);
    }

    [Fact]
    public async Task The_bracket_does_not_open_while_a_session_is_still_live()
    {
        var time = new TimerLog();
        var harness = new Harness([WorkloadA], waitClock: time);
        var lease = harness.LocalSessions.Enter(WorkloadA, Guid.NewGuid());

        var beginning = harness.Guard.BeginAsync(PluginInstance, default).AsTask();
        await time.TimerWithDue(TimeSpan.FromSeconds(30)).WaitAsync(Patience);
        beginning.IsCompleted.Should().BeFalse("the bracket must not open while the session is live");
        harness.LocalSessions.PendingWaiters.Should().Be(1, "Begin waits on the session's close, not on anything else");

        lease.Dispose();
        await using var bracket = await beginning.WaitAsync(Patience);

        harness.LocalSessions.IsLive(WorkloadA).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_that_never_closes_does_not_hold_the_bracket_shut()
    {
        var time = new TimerLog();
        var harness = new Harness([WorkloadA], evacuationTimeoutSeconds: 1, waitClock: time);
        using var neverLeaves = harness.LocalSessions.Enter(WorkloadA, Guid.NewGuid());

        await using var bracket = await BeginPastTheDeadlineAsync(harness, time);

        harness.Warnings.Should().ContainSingle(w => w.Contains(WorkloadA.ToString()));
    }

    [Fact]
    public async Task Every_workload_still_live_at_the_deadline_is_named_not_just_the_first()
    {
        var time = new TimerLog();
        var harness = new Harness([WorkloadA, WorkloadB], evacuationTimeoutSeconds: 1, waitClock: time);
        using var firstNeverLeaves = harness.LocalSessions.Enter(WorkloadA, Guid.NewGuid());
        using var secondNeverLeaves = harness.LocalSessions.Enter(WorkloadB, Guid.NewGuid());

        await using var bracket = await BeginPastTheDeadlineAsync(harness, time);

        harness.Warnings.Should().Contain(w => w.Contains(WorkloadA.ToString()));
        harness.Warnings.Should().Contain(w => w.Contains(WorkloadB.ToString()));
    }

    [Fact]
    public async Task The_wait_covers_every_workload_not_only_the_first()
    {
        var time = new TimerLog();
        var harness = new Harness([WorkloadA, WorkloadB], evacuationTimeoutSeconds: 1, waitClock: time);
        using var secondNeverLeaves = harness.LocalSessions.Enter(WorkloadB, Guid.NewGuid());

        await using var bracket = await BeginPastTheDeadlineAsync(harness, time);

        harness.Warnings.Should().ContainSingle(w => w.Contains(WorkloadB.ToString()));
    }

    [Fact]
    public async Task A_fence_that_expired_before_the_reload_finished_says_so_when_it_lifts()
    {
        var clock = new ManualClock();
        var harness = new Harness([WorkloadA], clock: clock, fenceMaxHoldSeconds: 60);

        var bracket = await harness.Guard.BeginAsync(PluginInstance, default);
        clock.Advance(TimeSpan.FromSeconds(61));
        await bracket.DisposeAsync();

        harness.Warnings.Should().ContainSingle(w => w.Contains(PluginInstance.ToString()) && w.Contains("expired"));
    }

    [Fact]
    public async Task A_fence_that_outlasted_its_reload_says_nothing()
    {
        var clock = new ManualClock();
        var harness = new Harness([WorkloadA], clock: clock, fenceMaxHoldSeconds: 60);

        var bracket = await harness.Guard.BeginAsync(PluginInstance, default);
        clock.Advance(TimeSpan.FromSeconds(59));
        await bracket.DisposeAsync();

        harness.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_reload_unwinds_rather_than_degrading_to_no_fence()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var harness = new Harness([WorkloadA]);

        await harness.Guard.Invoking(g => g.BeginAsync(PluginInstance, cancelled.Token).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();

        harness.Fence.IsFenced(WorkloadA, out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_reload_that_fenced_says_what_it_fenced()
    {
        var harness = new Harness([WorkloadA, WorkloadB]);

        await using var bracket = await harness.Guard.BeginAsync(PluginInstance, default);

        harness.Notices.Should().ContainSingle(n => n.Contains("2") && n.Contains(PluginInstance.ToString()));
    }

    [Fact]
    public async Task A_plugin_with_no_workload_instances_brackets_nothing()
    {
        var harness = new Harness([]);

        await using var bracket = await harness.Guard.BeginAsync(PluginInstance, default);

        harness.Evacuated.Should().BeEmpty();
        harness.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repository_that_cannot_answer_brackets_nothing_and_says_so()
    {
        var harness = new Harness([WorkloadA], repositoryThrows: true);

        await using var bracket = await harness.Guard.BeginAsync(PluginInstance, default);

        harness.Evacuated.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle(w => w.Contains(PluginInstance.ToString()));
    }

    [Fact]
    public async Task A_second_bracket_fences_again()
    {
        var harness = new Harness([WorkloadA]);

        await (await harness.Guard.BeginAsync(PluginInstance, default)).DisposeAsync();
        await using var second = await harness.Guard.BeginAsync(PluginInstance, default);

        harness.Fence.IsFenced(WorkloadA, out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_evacuation_that_throws_leaves_no_fence_standing()
    {
        var harness = new Harness([WorkloadA]);
        harness.Evacuator.OnEvacuate = _ => throw new InvalidOperationException("socket gone");

        await harness.Guard.Invoking(g => g.BeginAsync(PluginInstance, default).AsTask())
            .Should().ThrowAsync<InvalidOperationException>();

        harness.Fence.IsFenced(WorkloadA, out _).Should().BeFalse("nobody is left holding a bracket that never opened");
    }

    [Fact]
    public async Task Inside_a_turn_a_refusal_at_entry_raises_no_fence_even_for_an_instance_with_no_workloads()
    {
        var check = new ScriptedFenceCheck(refuseAt: 0);
        var harness = new Harness([], fenceCheck: check);

        var refusal = await harness.Guard.Invoking(g => g.BeginAsync(PluginInstance, default).AsTask())
            .Should().ThrowAsync<PluginRollTurnRefusedException>();

        refusal.Which.Kind.Should().Be(RefusalKind.LeaseLost);
    }

    [Fact]
    public async Task Inside_a_turn_a_failed_lookup_still_checks_before_returning()
    {
        var check = new ScriptedFenceCheck(refuseAt: 0);
        var harness = new Harness([WorkloadA], repositoryThrows: true, fenceCheck: check);

        await harness.Guard.Invoking(g => g.BeginAsync(PluginInstance, default).AsTask())
            .Should().ThrowAsync<PluginRollTurnRefusedException>();
    }

    [Fact]
    public async Task Inside_a_turn_a_refusal_after_the_lookup_raises_no_fence()
    {
        var check = new ScriptedFenceCheck(refuseAt: 1);
        var harness = new Harness([WorkloadA, WorkloadB], fenceCheck: check);

        await harness.Guard.Invoking(g => g.BeginAsync(PluginInstance, default).AsTask())
            .Should().ThrowAsync<PluginRollTurnRefusedException>();

        harness.Fence.IsFenced(WorkloadA, out _).Should().BeFalse();
        harness.Fence.IsFenced(WorkloadB, out _).Should().BeFalse();
        harness.Evacuated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_licensed_reload_is_checked_at_entry_and_again_before_the_fence()
    {
        var check = new ScriptedFenceCheck(refuseAt: -1);
        var harness = new Harness([WorkloadA], fenceCheck: check);

        await using var bracket = await harness.Guard.BeginAsync(PluginInstance, default);

        check.Calls.Should().Be(2);
        harness.Fence.IsFenced(WorkloadA, out _).Should().BeTrue();
    }

    private sealed class ScriptedFenceCheck(int refuseAt) : IPluginRollFenceCheck
    {
        public int Calls { get; private set; }

        public bool StoppingInsideTurn => false;

        public Task CheckBeforeFenceAsync(CancellationToken ct) =>
            Calls++ == refuseAt
                ? Task.FromException(new PluginRollTurnRefusedException(RefusalKind.LeaseLost))
                : Task.CompletedTask;
    }

    private static async Task<IAsyncDisposable> BeginPastTheDeadlineAsync(Harness harness, TimerLog time)
    {
        var beginning = harness.Guard.BeginAsync(PluginInstance, default).AsTask();
        await time.TimerWithDue(TimeSpan.FromSeconds(1)).WaitAsync(Patience);
        time.Advance(TimeSpan.FromSeconds(1));
        return await beginning.WaitAsync(Patience);
    }

    private sealed class Harness
    {
        public Harness(
            IReadOnlyList<Guid> workloads,
            int evacuationTimeoutSeconds = 30,
            bool repositoryThrows = false,
            TimeProvider? clock = null,
            int fenceMaxHoldSeconds = 3_600,
            IPluginRollFenceCheck? fenceCheck = null,
            TimeProvider? waitClock = null)
        {
            var options = new WorkloadGatewayOptions
            {
                InstallEvacuationTimeoutSeconds = evacuationTimeoutSeconds,
                InstallFenceMaxHoldSeconds = fenceMaxHoldSeconds,
            };

            var repository = Substitute.For<IWorkloadInstanceRepository>();
            if (repositoryThrows)
            {
                repository.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns<Task<IReadOnlyList<WorkloadInstance>>>(_ => throw new InvalidOperationException("no database"));
            }
            else
            {
                var now = DateTimeOffset.UtcNow;
                IReadOnlyList<WorkloadInstance> rows =
                    [.. workloads.Select(id => WorkloadInstance.Create(id, PluginInstance, "matter", $"wl-{id:N}", now))];
                repository.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(call =>
                    {
                        call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                        return rows;
                    });
            }

            var services = new ServiceCollection();
            services.AddScoped(_ => repository);
            var provider = services.BuildServiceProvider();

            Fence = new WorkloadRegistrationFence(clock ?? TimeProvider.System);
            LocalSessions = new ObservationLocalSessions(TimeProvider.System);
            Evacuator = new RecordingEvacuator(Evacuated);

            Guard = new WorkloadSessionReloadGuard(
                Fence,
                Evacuator,
                LocalSessions,
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(options),
                fenceCheck ?? new ScriptedFenceCheck(refuseAt: -1),
                new CapturingLogger<WorkloadSessionReloadGuard>(Warnings, Notices),
                waitClock ?? TimeProvider.System);
        }

        public List<Guid> Evacuated { get; } = [];

        public List<string> Warnings { get; } = [];

        public List<string> Notices { get; } = [];

        public WorkloadRegistrationFence Fence { get; }

        public ObservationLocalSessions LocalSessions { get; }

        public RecordingEvacuator Evacuator { get; }

        public WorkloadSessionReloadGuard Guard { get; }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ticks;

        public void Advance(TimeSpan by) => ticks += by.Ticks;
    }

    private sealed class RecordingEvacuator(List<Guid> evacuated) : IWorkloadLocalSessionEvacuator
    {
        public Action<Guid>? OnEvacuate { get; set; }

        public ValueTask<bool> EvacuateLocalAsync(Guid instanceId, string reason, CancellationToken cancellationToken = default)
        {
            OnEvacuate?.Invoke(instanceId);
            evacuated.Add(instanceId);
            return ValueTask.FromResult(true);
        }
    }

    private sealed class CapturingLogger<T>(List<string> warnings, List<string> notices) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                warnings.Add(formatter(state, exception));
            }
            else
            {
                notices.Add(formatter(state, exception));
            }
        }
    }
}
