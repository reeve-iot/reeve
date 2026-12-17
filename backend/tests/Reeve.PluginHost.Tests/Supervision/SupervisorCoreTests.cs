using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Supervision;
using Xunit;

namespace Reeve.PluginHost.Tests.Supervision;

public sealed class SupervisorCoreTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();
    private static readonly IReadOnlyList<string> Contracts = ["input"];

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly ScriptedControl control = new();
    private readonly RecordingStore store = new();

    private static InstanceBuild Build(long version) => new("fixture.plugin", "sha", null, version);

    private static DesiredInstances Set(long generation, params (Guid Id, long Version)[] instances) =>
        new(generation, [.. instances.Select(instance => new DesiredInstance(instance.Id, Build(instance.Version)))]);

    private SupervisorCore Core() => new(control, store, clock, "build-1", NullLogger.Instance);

    private static InstanceState.Running Running(long version) =>
        new(Contracts, Build(version), ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch));

    [Fact]
    public async Task An_older_set_sent_after_a_newer_one_starts_and_stops_nothing()
    {
        var kept = Guid.NewGuid();
        var lagging = Guid.NewGuid();
        var core = Core();
        control.Answer(kept, Running(1));
        await core.EnsureAsync(Set(2, (kept, 1)));
        await control.Calls(1);

        var answer = await core.EnsureAsync(Set(1, (lagging, 1)));

        answer.Generation.Should().Be(2);
        answer.Instances.Select(instance => instance.InstanceId).Should().Equal(kept);
        control.Log.Should().Equal($"start:{kept}");
        store.Writes.Should().OnlyContain(state => state.Generation == 2);
    }

    [Fact]
    public async Task A_set_that_dismisses_an_instance_during_its_start_stops_it_once_the_start_ends_and_an_older_set_cannot_revive_it()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Hold(id, "start");
        control.Answer(id, Running(1));
        await core.EnsureAsync(Set(2, (id, 1)));
        await control.Calls(1);

        await core.EnsureAsync(Set(3));
        control.Let(id, "start");
        await control.Calls(2);
        await core.EnsureAsync(Set(2, (id, 1)));

        control.Log.Should().Equal($"start:{id}", $"stop:{id}");
        (await core.OperateAsync(id, new InstanceOperation.Stop())).Should().BeOfType<OperatorAnswer.Accepted>();
        core.Observed().Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task An_equal_generation_applies_nothing_new_and_still_retries_a_due_start()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData)));
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.BackingOff));
        control.Answer(id, Running(1));

        await core.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(2);

        control.Log.Should().Equal($"start:{id}", $"start:{id}");
    }

    [Fact]
    public async Task A_back_off_waits_for_its_interval_on_the_clock()
    {
        var id = Guid.NewGuid();
        var core = Core();
        var failure = new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData));
        control.Answer(id, failure);
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Attempts == 1));
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Attempts == 2));

        await core.EnsureAsync(Set(1, (id, 1)));
        clock.Advance(SupervisorTimings.EnsureInterval - TimeSpan.FromSeconds(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        control.Log.Should().HaveCount(2);

        control.Answer(id, Running(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(3);

        control.Log.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_resumed_supervisor_starts_its_wanted_instances_and_keeps_a_stored_back_off()
    {
        var wanted = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        var retryAt = clock.GetUtcNow() + SupervisorTimings.EnsureInterval;
        var persisted = new SupervisorState
        {
            Generation = 7,
            Instances =
            [
                new PersistedInstance(wanted, PersistedWant.Wanted, Build(1), PersistedPhase.Idle, 0, null, 0, null),
                new PersistedInstance(waiting, PersistedWant.Wanted, Build(1), PersistedPhase.BackingOff, 2, retryAt, 1, InstanceFaults.StartFailed),
            ],
        };
        control.Answer(wanted, Running(1));
        var core = Core();

        core.Resume(persisted);
        await control.Calls(1);
        var observed = core.Observed();

        control.Log.Should().Equal($"start:{wanted}");
        observed.Generation.Should().Be(7);
        observed.Instances.Single(instance => instance.InstanceId == waiting).State.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task An_operator_reload_answers_when_the_reload_ends_and_a_reload_of_a_stopped_instance_is_refused()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, Running(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        (await core.OperateAsync(id, new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        control.Hold(id, "reload");

        var reload = core.OperateAsync(id, new InstanceOperation.Reload());
        await control.Calls(2);
        reload.IsCompleted.Should().BeFalse();
        control.Let(id, "reload");
        var answer = await reload.WaitAsync(Guard);

        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        (await core.OperateAsync(id, new InstanceOperation.Stop())).Should().BeOfType<OperatorAnswer.Accepted>();
        (await core.OperateAsync(id, new InstanceOperation.Reload())).Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotRunning);
        (await core.OperateAsync(Guid.NewGuid(), new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotEnabled);
    }

    [Fact]
    public async Task A_failed_store_write_is_reported_by_the_ensure_and_stored_by_the_next_one()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, Running(1));
        control.Hold(id, "start");
        store.FailNext = true;

        var failed = () => core.EnsureAsync(Set(1, (id, 1)));
        await failed.Should().ThrowAsync<IOException>();
        control.Let(id, "start");
        await core.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(1);

        store.Writes.Should().ContainSingle().Which.Generation.Should().Be(1);
    }

    private sealed class RecordingStore : ISupervisorStore
    {
        private readonly object gate = new();
        private readonly List<SupervisorState> writes = [];
        private readonly List<(Func<SupervisorState, bool> Condition, TaskCompletionSource Signal)> waiting = [];

        public bool FailNext { get; set; }

        public IReadOnlyList<SupervisorState> Writes
        {
            get
            {
                lock (gate)
                {
                    return [.. writes];
                }
            }
        }

        public Task WhenWritten(Func<SupervisorState, bool> condition)
        {
            lock (gate)
            {
                if (writes.Any(condition))
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((condition, signal));
                return signal.Task.WaitAsync(Guard);
            }
        }

        public Task WriteAsync(SupervisorState state)
        {
            lock (gate)
            {
                if (FailNext)
                {
                    FailNext = false;
                    throw new IOException("The store is down.");
                }

                writes.Add(state);
                foreach (var (condition, signal) in waiting.ToList())
                {
                    if (condition(state))
                    {
                        waiting.Remove((condition, signal));
                        signal.TrySetResult();
                    }
                }
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedControl : IInstanceControl
    {
        private readonly object gate = new();
        private readonly List<string> log = [];
        private readonly Dictionary<Guid, InstanceState> answers = [];
        private readonly Dictionary<(Guid, string), TaskCompletionSource> holds = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

        public IReadOnlyList<string> Log
        {
            get
            {
                lock (gate)
                {
                    return [.. log];
                }
            }
        }

        public void Answer(Guid id, InstanceState state)
        {
            lock (gate)
            {
                answers[id] = state;
            }
        }

        public void Hold(Guid id, string step)
        {
            lock (gate)
            {
                holds[(id, step)] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Let(Guid id, string step)
        {
            lock (gate)
            {
                holds.Remove((id, step), out var held);
                held?.TrySetResult();
            }
        }

        public Task Calls(int count)
        {
            lock (gate)
            {
                if (log.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task.WaitAsync(Guard);
            }
        }

        public Task<InstanceState> StartAsync(Guid instanceId, InstanceBuild build) => StepAsync(instanceId, "start");

        public Task<InstanceState> ReloadAsync(Guid instanceId, InstanceBuild build) => StepAsync(instanceId, "reload");

        public Task<InstanceState> StopAsync(Guid instanceId) => StepAsync(instanceId, "stop");

        private async Task<InstanceState> StepAsync(Guid instanceId, string step)
        {
            TaskCompletionSource? hold;
            lock (gate)
            {
                log.Add($"{step}:{instanceId}");
                foreach (var (count, signal) in waiting.ToList())
                {
                    if (log.Count >= count)
                    {
                        waiting.Remove((count, signal));
                        signal.TrySetResult();
                    }
                }

                hold = holds.GetValueOrDefault((instanceId, step));
            }

            if (hold is not null)
            {
                await hold.Task.WaitAsync(Guard);
            }

            lock (gate)
            {
                return step == "stop" ? new InstanceState.Stopped() : answers[instanceId];
            }
        }
    }
}
