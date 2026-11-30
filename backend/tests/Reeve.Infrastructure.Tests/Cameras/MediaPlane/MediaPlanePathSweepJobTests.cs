using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public sealed class MediaPlanePathSweepJobTests
{
    private sealed class Sweeps : IMediaPlanePathSweep
    {
        private int runs;

        public int Runs => Volatile.Read(ref runs);

        public Exception? Throws { get; set; }

        public bool Pending { get; set; }

        public Action? During;

        public Task<MediaPlaneSweepOutcome> SweepAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref runs);
            Interlocked.Exchange(ref During, null)?.Invoke();
            return Throws is null
                ? Task.FromResult(new MediaPlaneSweepOutcome(0, Pending))
                : Task.FromException<MediaPlaneSweepOutcome>(Throws);
        }
    }

    private readonly CountingTime time = new();
    private readonly Sweeps sweeps = new();
    private readonly FakeGenerationStore generations = new();

    public MediaPlanePathSweepJobTests() => generations.Publish((MediaPlaneReconciler.Type, "switches as loaded"));

    private MediaPlanePathSweepJob Job()
    {
        var services = new ServiceCollection();
        services.AddScoped<IMediaPlanePathSweep>(_ => sweeps);
        return new MediaPlanePathSweepJob(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MediaPlanePathSweepJob>.Instance,
            generations,
            time);
    }

    private static Task UntilAsync(Func<bool> condition, string because) => CountingTime.UntilAsync(condition, because);

    [Fact]
    public async Task While_owned_the_sweep_runs_at_the_start_then_hourly_and_stops_with_the_tenure()
    {
        var run = new OwnedJobRun<MediaPlanePathSweepJob>(Job(), time, MediaPlanePathSweepJob.Key);
        await UntilAsync(() => sweeps.Runs == 1 && time.Timers >= 1, "the first sweep ran at the start");
        time.Advance(MediaPlanePathSweepJob.SweepInterval);
        await UntilAsync(() => sweeps.Runs == 2, "the hour brought the next sweep");

        await run.LoseAsync();
        time.Advance(MediaPlanePathSweepJob.SweepInterval * 3);

        sweeps.Runs.Should().Be(2, "no sweep starts once the tenure ended");
    }

    [Fact]
    public async Task A_sweep_that_left_holds_behind_or_failed_comes_back_within_the_minute_not_the_hour()
    {
        sweeps.Pending = true;
        var run = new OwnedJobRun<MediaPlanePathSweepJob>(Job(), time, MediaPlanePathSweepJob.Key);
        await UntilAsync(() => sweeps.Runs == 1 && time.Timers >= 1, "the first sweep ran");

        time.Advance(MediaPlanePathSweepJob.RetryInterval);
        await UntilAsync(() => sweeps.Runs == 2 && time.Timers >= 2, "a sweep that left work behind is retried after a minute");

        sweeps.Pending = false;
        sweeps.Throws = new InvalidOperationException("the plane is unreachable");
        time.Advance(MediaPlanePathSweepJob.RetryInterval);
        await UntilAsync(() => sweeps.Runs == 3 && time.Timers >= 3, "the third sweep ran and failed, and the loop waits again");
        time.Advance(MediaPlanePathSweepJob.RetryInterval);
        await UntilAsync(() => sweeps.Runs == 4, "a failed sweep is retried after a minute and does not end the loop");

        await run.LoseAsync();
    }

    [Fact]
    public async Task A_switch_write_wakes_the_sweep_once_this_replica_applies_it_and_not_before()
    {
        var run = new OwnedJobRun<MediaPlanePathSweepJob>(Job(), time, MediaPlanePathSweepJob.Key);
        await UntilAsync(() => sweeps.Runs == 1 && time.Timers >= 1, "the first sweep ran");

        sweeps.Runs.Should().Be(1, "nothing was applied, so the sweep waits for its interval, and the clock has not moved");

        generations.Publish((MediaPlaneReconciler.Type, "webrtc and fmp4 off"));
        await UntilAsync(() => sweeps.Runs == 2, "applying the write woke the sweep without the hour passing");

        await run.LoseAsync();
    }

    [Fact]
    public async Task A_write_applied_while_a_sweep_runs_brings_another_sweep_at_once()
    {
        sweeps.During = () => generations.Publish((MediaPlaneReconciler.Type, "applied mid-sweep"));
        var run = new OwnedJobRun<MediaPlanePathSweepJob>(Job(), time, MediaPlanePathSweepJob.Key);

        await UntilAsync(() => sweeps.Runs == 2, "the sweep that may have read the old switches is followed by one that reads the new");

        await run.LoseAsync();
    }

    [Fact]
    public async Task A_change_to_another_type_does_not_wake_the_sweep()
    {
        var run = new OwnedJobRun<MediaPlanePathSweepJob>(Job(), time, MediaPlanePathSweepJob.Key);
        await UntilAsync(() => sweeps.Runs == 1 && time.Timers >= 1, "the first sweep ran");

        generations.Publish(("device", "a device renamed"));
        generations.Publish((MediaPlaneReconciler.Type, "a switch applied after it"));
        await UntilAsync(() => sweeps.Runs >= 2, "the switch write woke the sweep");
        await run.LoseAsync();

        sweeps.Runs.Should().Be(2, "the other type's change brought no sweep of its own");
    }

    [Fact]
    public async Task A_refused_tenure_check_leaves_the_plane_alone()
    {
        var context = new TestOwnedContext(MediaPlanePathSweepJob.Key);
        context.Revoke();

        var tick = () => Job().RunSweepTickAsync(context, CancellationToken.None);

        await tick.Should().ThrowAsync<OwnershipLostException>();
        sweeps.Runs.Should().Be(0);
    }

    [Fact]
    public async Task A_timeout_inside_the_sweep_is_a_failed_tick_to_retry_soon_not_the_tenure_ending()
    {
        sweeps.Throws = new TaskCanceledException("the plane did not answer");

        var tick = await Job().RunSweepTickAsync(new TestOwnedContext(MediaPlanePathSweepJob.Key), CancellationToken.None);

        tick.Again.Should().BeTrue("a failed sweep comes back within the minute");
    }
}
