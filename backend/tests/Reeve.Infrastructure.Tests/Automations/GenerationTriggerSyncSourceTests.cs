using AwesomeAssertions;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class GenerationTriggerSyncSourceTests
{
    private static readonly Guid KnownDevice = Guid.NewGuid();

    private readonly FakePhase _phase = new(ReplicaPhase.Serving);

    private static AutomationState AutomationWithOneTrigger(out Guid triggerId)
    {
        var automation = new AutomationRow(Guid.NewGuid(), true, Guid.NewGuid(), null, false, Guid.NewGuid());
        var trigger = new TriggerRow(Guid.NewGuid(), automation.Id, "Pulse", "{}", true);
        triggerId = trigger.Id;
        return AutomationState.Build([automation], [trigger]);
    }

    private static DeviceState Devices() =>
        DeviceState.Load([new DeviceRow(KnownDevice, "Lamp", "Light", null, [])], build: 1, threshold: 0);

    private GenerationTriggerSyncSource Source(bool serves, AutomationState? automations, DeviceState? devices) =>
        new(new Runner(serves), new View<AutomationState>(automations), new View<DeviceState>(devices), _phase);

    [Fact]
    public async Task Answers_null_when_the_replica_does_not_serve()
    {
        var source = Source(serves: false, AutomationWithOneTrigger(out _), Devices());

        (await source.TryReadAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Answers_the_enabled_triggers_and_the_device_set_of_one_generation()
    {
        var source = Source(serves: true, AutomationWithOneTrigger(out var triggerId), Devices());

        var input = await source.TryReadAsync(CancellationToken.None);

        input!.EnabledTriggers.Select(row => row.Id).Should().Equal(triggerId);
        input.DeviceExists(KnownDevice).Should().BeTrue();
        input.DeviceExists(Guid.NewGuid()).Should().BeFalse();
    }

    [Fact]
    public async Task Refuses_a_serving_pin_that_lacks_a_state_instead_of_reporting_a_replica_that_does_not_serve()
    {
        var source = Source(serves: true, automations: null, Devices());

        var read = () => source.TryReadAsync(CancellationToken.None);

        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Waits_until_the_phase_is_serving()
    {
        _phase.Set(ReplicaPhase.Loading);
        var source = Source(serves: true, AutomationWithOneTrigger(out _), Devices());

        var wait = source.WaitUntilServingAsync(TimeSpan.FromMinutes(10), CancellationToken.None);
        wait.IsCompleted.Should().BeFalse();

        _phase.Set(ReplicaPhase.Serving);
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Gives_up_waiting_after_the_bound()
    {
        _phase.Set(ReplicaPhase.Loading);
        var source = Source(serves: true, AutomationWithOneTrigger(out _), Devices());

        var wait = () => source.WaitUntilServingAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        await wait.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Stops_waiting_when_the_caller_cancels()
    {
        _phase.Set(ReplicaPhase.Loading);
        var source = Source(serves: true, AutomationWithOneTrigger(out _), Devices());
        using var cts = new CancellationTokenSource();

        var wait = source.WaitUntilServingAsync(TimeSpan.FromMinutes(10), cts.Token);
        cts.Cancel();

        await wait.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class Runner(bool serves) : IConfigActionRunner
    {
        public async Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            if (!serves) return false;
            await action(cancellationToken);
            return true;
        }
    }

    private sealed class View<TState>(TState? state) : IConfigView<TState> where TState : class
    {
        public TState? TryGet() => state;
    }

    private sealed class FakePhase(ReplicaPhase initial) : IReplicaPhase
    {
        private readonly object _gate = new();
        private readonly List<(ReplicaPhase Seen, TaskCompletionSource<ReplicaPhase> Changed)> _waits = [];
        private ReplicaPhase _current = initial;

        public ReplicaPhase Current
        {
            get { lock (_gate) return _current; }
        }

        public void Set(ReplicaPhase phase)
        {
            List<TaskCompletionSource<ReplicaPhase>> ready;
            lock (_gate)
            {
                _current = phase;
                ready = [.. _waits.Where(wait => wait.Seen != phase).Select(wait => wait.Changed)];
                _waits.RemoveAll(wait => wait.Seen != phase);
            }
            foreach (var wait in ready) wait.TrySetResult(phase);
        }

        public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<ReplicaPhase> changed;
            lock (_gate)
            {
                if (_current != seen) return Task.FromResult(_current);
                changed = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waits.Add((seen, changed));
            }
            cancellationToken.Register(() => changed.TrySetCanceled(cancellationToken));
            return changed.Task;
        }
    }
}
