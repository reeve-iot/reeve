using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceHistoryOrphanSweepJobTests
{
    private readonly CountingTime time = new();
    private readonly FakeClusterBus bus = new();
    private readonly IDeviceHistoryStore store = Substitute.For<IDeviceHistoryStore>();
    private int finds;

    private DeviceHistoryOrphanSweepJob Job(IDeviceHistorySweepSignal signal)
    {
        var services = new ServiceCollection().AddScoped(_ => store).BuildServiceProvider();
        return new DeviceHistoryOrphanSweepJob(
            services.GetRequiredService<IServiceScopeFactory>(), signal, time, NullLogger<DeviceHistoryOrphanSweepJob>.Instance);
    }

    private static Task UntilAsync(Func<bool> condition, string because) => CountingTime.UntilAsync(condition, because);

    [Fact]
    public async Task While_owned_passes_repeat_while_each_finds_work_then_the_loop_waits_and_stops_with_the_tenure()
    {
        var orphan = Guid.NewGuid();
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<IReadOnlyList<Guid>>(Interlocked.Increment(ref finds) <= 2 ? [orphan] : []));
        store.DeleteHistoryAsync(orphan, Arg.Any<CancellationToken>()).Returns(10L);
        var run = new OwnedJobRun<DeviceHistoryOrphanSweepJob>(
            Job(new DeviceHistorySweepSignal(time, bus)), time, DeviceHistoryOrphanSweepJob.Key);
        await UntilAsync(() => time.Timers >= 1, "the boot delay is registered");
        Volatile.Read(ref finds).Should().Be(0, "the first pass waits out the boot delay");

        time.Advance(DeviceHistoryOrphanSweepJob.BootDelay);
        await UntilAsync(() => Volatile.Read(ref finds) == 3 && time.Timers >= 2, "two passes found work, the third found none, and the loop waits");
        await store.Received(2).DeleteHistoryAsync(orphan, Arg.Any<CancellationToken>());
        time.Advance(DeviceHistoryOrphanSweepJob.Interval);
        await UntilAsync(() => Volatile.Read(ref finds) == 4, "the interval brought the next pass");

        await run.LoseAsync();
        time.Advance(DeviceHistoryOrphanSweepJob.Interval * 3);

        Volatile.Read(ref finds).Should().Be(4, "no pass starts once the tenure ended");
    }

    [Fact]
    public async Task A_request_made_while_a_pass_runs_starts_another_pass_instead_of_being_lost()
    {
        var firstPassRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref finds) == 1)
            {
                firstPassRunning.SetResult();
                await releaseFirstPass.Task;
            }

            return (IReadOnlyList<Guid>)[];
        });
        var signal = new DeviceHistorySweepSignal(time, new FakeClusterBus());
        var run = new OwnedJobRun<DeviceHistoryOrphanSweepJob>(Job(signal), time, DeviceHistoryOrphanSweepJob.Key);
        await UntilAsync(() => time.Timers >= 1, "the boot delay is registered");
        time.Advance(DeviceHistoryOrphanSweepJob.BootDelay);
        await firstPassRunning.Task.WaitAsync(TimeSpan.FromSeconds(30));

        signal.Request();
        releaseFirstPass.SetResult();

        await UntilAsync(() => Volatile.Read(ref finds) == 2, "the request made during the pass started another");
        await run.LoseAsync();
    }

    [Fact]
    public async Task A_request_made_on_a_peer_reaches_the_owner_for_as_long_as_it_owns_the_kind()
    {
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref finds);
            return Task.FromResult<IReadOnlyList<Guid>>([]);
        });
        var run = new OwnedJobRun<DeviceHistoryOrphanSweepJob>(
            Job(new DeviceHistorySweepSignal(time, bus)), time, DeviceHistoryOrphanSweepJob.Key);
        await UntilAsync(() => time.Timers >= 1, "the boot delay is registered");
        time.Advance(DeviceHistoryOrphanSweepJob.BootDelay);
        await UntilAsync(() => Volatile.Read(ref finds) == 1 && time.Timers >= 2, "the first pass ran and the loop waits");
        bus.HandlerCount(ClusterChannels.DeviceHistorySweepRequested)
            .Should().Be(1, "the owner listens for requests made elsewhere");

        await bus.DeliverAsync(ClusterChannels.DeviceHistorySweepRequested, new ClusterSignal());
        await UntilAsync(() => Volatile.Read(ref finds) == 2, "the peer's request started a pass");

        await run.LoseAsync();
        bus.HandlerCount(ClusterChannels.DeviceHistorySweepRequested)
            .Should().Be(0, "a replica that lost the kind stops listening");
    }

    [Fact]
    public void A_request_is_sent_to_the_peers_as_well_as_woken_locally()
    {
        var signal = new DeviceHistorySweepSignal(time, bus);

        signal.Request();

        bus.Published.Should().ContainSingle(sent => sent.Channel == ClusterChannels.DeviceHistorySweepRequested);
    }
}
