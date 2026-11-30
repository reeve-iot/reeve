using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadLockProviderTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task The_libraries_key_reaches_the_mutex_provider_unchanged()
    {
        var provider = new ScriptedMutexProvider();
        provider.Answer(new ScriptedMutex("workload:instance:42"));
        var locks = new WorkloadLockProvider(provider);

        var held = await locks.TryAcquireAsync("workload:instance:42", CancellationToken.None).WaitAsync(Bound);

        held.Should().NotBeNull();
        provider.Asked.Should().ContainSingle().Which.Key.Should().Be("workload:instance:42");
    }

    [Fact]
    public async Task Taken_answers_null()
    {
        var locks = new WorkloadLockProvider(new ScriptedMutexProvider());

        (await locks.TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound)).Should().BeNull();
    }

    [Fact]
    public async Task A_held_key_is_refused_until_it_is_released()
    {
        await using var rig = new MutexRig();
        var locks = new WorkloadLockProvider(rig.Provider);
        var first = await locks.TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound);

        (await locks.TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound)).Should().BeNull();
        await first!.DisposeAsync();

        var second = await locks.TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound);
        second.Should().NotBeNull("the release was awaited");
        await second!.DisposeAsync();
    }

    [Fact]
    public async Task Validity_follows_the_mutex()
    {
        var mutex = new ScriptedMutex("k");
        var provider = new ScriptedMutexProvider();
        provider.Answer(mutex);
        var held = (await new WorkloadLockProvider(provider).TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound))!;

        (await held.IsValidAsync()).Should().BeTrue();
        mutex.Valid = false;

        (await held.IsValidAsync()).Should().BeFalse("an action in flight re-checks and finds the tenure over");
    }

    [Theory]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    public async Task A_phase_that_is_not_serving_ends_validity_for_good(ReplicaPhase phase)
    {
        await using var rig = new MutexRig();
        var held = (await new WorkloadLockProvider(rig.Provider).TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound))!;
        (await held.IsValidAsync()).Should().BeTrue();

        rig.Phase.Set(phase);
        await InvalidAsync(held);
        rig.Phase.Set(ReplicaPhase.Serving);

        (await held.IsValidAsync()).Should().BeFalse("after readmission the old lock stays invalid");
        await held.DisposeAsync();
    }

    [Fact]
    public async Task Validity_ends_when_the_mutex_passes_its_deadline()
    {
        await using var rig = new MutexRig();
        var held = (await new WorkloadLockProvider(rig.Provider).TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound))!;

        rig.Slots.RenewScript = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return SlotRenewResult.Renewed;
        };
        await rig.AdvanceAsync(rig.Options.TimeToLive + TimeSpan.FromSeconds(1));

        (await held.IsValidAsync()).Should().BeFalse();
        await held.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_releases_the_mutex_once_and_does_not_throw()
    {
        await using var rig = new MutexRig();
        var held = (await new WorkloadLockProvider(rig.Provider).TryAcquireAsync("k", CancellationToken.None).WaitAsync(Bound))!;

        await held.DisposeAsync().AsTask().WaitAsync(Bound);
        await held.DisposeAsync().AsTask().WaitAsync(Bound);

        rig.Slots.Releases.Should().ContainSingle();
        rig.Slots.ValidRows("k").Should().Be(0);
    }

    private static Task InvalidAsync(IWorkloadLock held) => Spin.UntilAsync(async () => !await held.IsValidAsync(), Bound);
}
