using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class BoundedHealthReadsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 10, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider time = new(Now);

    [Fact]
    public async Task A_getter_that_does_not_return_costs_its_own_report_as_unhealthy_and_the_read_still_ends()
    {
        var hung = Guid.NewGuid();
        using var gate = new ManualResetEventSlim(false);
        var reads = Reads(_ => { gate.Wait(); return Report(PluginHealthStatus.Healthy); });

        var pending = reads.ReadAsync([hung], CancellationToken.None);
        time.Advance(BoundedHealthReads.Budget);
        var health = await pending;

        health.Should().ContainSingle().Which.Should().Be(new Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus(
            hung, "Unhealthy", "The plugin's health getter did not answer within 2 s."));
        gate.Set();
    }

    [Fact]
    public async Task A_getter_that_stays_hung_across_ticks_is_logged_once()
    {
        using var gate = new ManualResetEventSlim(false);
        var logger = new RecordingLogger<BoundedHealthReadsTests>();
        var reads = new BoundedHealthReads(_ => { gate.Wait(); return Report(PluginHealthStatus.Healthy); }, _ => 1, time, logger);
        Guid[] hung = [Guid.NewGuid()];

        for (var tick = 0; tick < 3; tick++)
        {
            var pending = reads.ReadAsync(hung, CancellationToken.None);
            time.Advance(BoundedHealthReads.Budget);
            await pending;
        }

        logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Should().ContainSingle();
        gate.Set();
    }

    [Fact]
    public async Task Once_the_hung_getter_returns_the_next_tick_carries_its_fresh_report()
    {
        var hung = Guid.NewGuid();
        using var gate = new ManualResetEventSlim(false);
        var reads = Reads(_ => { gate.Wait(); return Report(PluginHealthStatus.Healthy, "Ready."); });
        var first = reads.ReadAsync([hung], CancellationToken.None);
        time.Advance(BoundedHealthReads.Budget);
        await first;

        gate.Set();
        SpinWait.SpinUntil(() => reads.Read(hung).Status == PluginHealthStatus.Healthy, TimeSpan.FromSeconds(30)).Should().BeTrue();
        var next = await reads.ReadAsync([hung], CancellationToken.None);

        next.Should().ContainSingle().Which.Status.Should().Be("Healthy");
        next[0].Message.Should().Be("Ready.");
    }

    [Fact]
    public async Task A_throwing_getter_reads_unhealthy_with_its_exception_type_and_leaves_the_other_reports_standing()
    {
        var throwing = Guid.NewGuid();
        var healthy = Guid.NewGuid();
        var reads = Reads(id => id == throwing ? throw new InvalidOperationException("secret payload") : Report(PluginHealthStatus.Healthy, "Ready."));

        var health = await reads.ReadAsync([throwing, healthy], CancellationToken.None);

        health.Single(item => item.InstanceId == throwing).Should().Be(new Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus(
            throwing, "Unhealthy", "The plugin's health getter threw InvalidOperationException."));
        health.Single(item => item.InstanceId == healthy).Message.Should().Be("Ready.");
    }

    [Fact]
    public void A_single_read_of_a_throwing_getter_returns_unhealthy_instead_of_throwing()
    {
        var reads = Reads(_ => throw new NullReferenceException());

        var report = reads.Read(Guid.NewGuid());

        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        report.Message.Should().Be("The plugin's health getter threw NullReferenceException.");
    }

    [Fact]
    public void A_single_read_returns_the_getters_own_report()
    {
        var reads = Reads(_ => Report(PluginHealthStatus.Healthy, "Ready."));

        reads.Read(Guid.NewGuid()).Should().Be(Report(PluginHealthStatus.Healthy, "Ready."));
    }

    [Fact]
    public async Task A_single_read_of_a_hung_getter_ends_on_the_injected_clock_and_the_next_read_answers_at_once()
    {
        var hung = Guid.NewGuid();
        using var gate = new ManualResetEventSlim(false);
        var clock = new TimerSignalingClock(time);
        var reads = new BoundedHealthReads(_ => { gate.Wait(); return Report(PluginHealthStatus.Healthy); }, _ => 1, clock, NullLogger.Instance);

        var first = Task.Run(() => reads.Read(hung));
        await clock.TimerCreated.Task.WaitAsync(Guard);
        time.Advance(BoundedHealthReads.Budget);
        (await first.WaitAsync(Guard)).Message.Should().Be("The plugin's health getter did not answer within 2 s.");

        var again = await Task.Run(() => reads.Read(hung)).WaitAsync(Guard);
        var listed = await reads.ReadAsync([hung], CancellationToken.None).WaitAsync(Guard);

        again.Status.Should().Be(PluginHealthStatus.Unhealthy);
        listed.Should().ContainSingle().Which.Status.Should().Be("Unhealthy");
        gate.Set();
    }

    [Fact]
    public async Task A_restarted_instance_is_read_afresh_instead_of_reporting_the_previous_copys_hung_read()
    {
        var id = Guid.NewGuid();
        using var gate = new ManualResetEventSlim(false);
        var incarnation = 1L;
        var calls = 0;
        var firstGetterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new BoundedHealthReads(
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstGetterEntered.SetResult();
                    gate.Wait();
                }
                return Report(PluginHealthStatus.Healthy, "Ready.");
            },
            _ => Interlocked.Read(ref incarnation), time, NullLogger.Instance);
        var first = reads.ReadAsync([id], CancellationToken.None);
        await firstGetterEntered.Task.WaitAsync(Guard);
        time.Advance(BoundedHealthReads.Budget);
        (await first).Single().Status.Should().Be("Unhealthy");

        Interlocked.Exchange(ref incarnation, 2);
        var afterRestart = await reads.ReadAsync([id], CancellationToken.None).WaitAsync(Guard);

        afterRestart.Single().Message.Should().Be("Ready.");
        gate.Set();
    }

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private BoundedHealthReads Reads(Func<Guid, PluginHealthReport> read) => new(read, _ => 1, time, NullLogger.Instance);

    private sealed class TimerSignalingClock(FakeTimeProvider inner) : TimeProvider
    {
        internal TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            TimerCreated.TrySetResult();
            return timer;
        }
    }

    private static PluginHealthReport Report(PluginHealthStatus status, string? message = null) => new(status, message, Now);
}
