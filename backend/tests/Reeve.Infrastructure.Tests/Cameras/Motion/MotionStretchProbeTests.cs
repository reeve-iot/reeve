using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class MotionStretchProbeTests : IDisposable
{
    private static readonly Guid Camera = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Stretch = Guid.Parse("cccccccc-0000-0000-0000-000000000001");

    private readonly CountingFakeTimeProvider time = new(new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly IMotionStretchLedger ledger = Substitute.For<IMotionStretchLedger>();
    private readonly MotionStretchCloser closer;
    private readonly MotionStretchProbe probe;

    public MotionStretchProbeTests()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        closer = new MotionStretchCloser(
            ledger, Substitute.For<IMotionCameraCheck>(), Substitute.For<IMotionEdgePublisher>(), time, lifetime,
            NullLogger<MotionStretchCloser>.Instance);
        probe = new MotionStretchProbe(closer, time, NullLogger<MotionStretchProbe>.Instance);
        ledger.GetOverdueAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<string>>([]));
    }

    public void Dispose()
    {
        probe.Dispose();
        closer.Dispose();
    }

    private async Task StartLoopAsync()
    {
        await probe.StartAsync(CancellationToken.None);
        await Spin.UntilAsync(() => time.TimersCreated > 0);

        time.TimersCreated.Should().Be(1, "the probe loop makes exactly one periodic timer");
    }

    private int ProbeReads => ledger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IMotionStretchLedger.GetOverdueAsync));

    private async Task WaitForReadsAsync(int count)
    {
        await Spin.UntilAsync(() => ProbeReads >= count);

        ProbeReads.Should().Be(count);
    }

    [Fact]
    public async Task There_is_no_probe_at_start_up_and_one_every_thirty_seconds_after()
    {
        await StartLoopAsync();
        ProbeReads.Should().Be(0, "a restarted single node is covered by the first tick, not by a start-up probe");

        time.Advance(TimeSpan.FromSeconds(29));
        time.TimerFires.Should().Be(0, "no tick is due before 30 s");
        ProbeReads.Should().Be(0);

        time.Advance(TimeSpan.FromSeconds(1));
        time.TimerFires.Should().Be(1);
        await WaitForReadsAsync(1);

        time.Advance(TimeSpan.FromSeconds(30));
        await WaitForReadsAsync(2);
        await probe.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_failed_tick_does_not_end_the_loop()
    {
        var member = $"{Camera:N}|{Stretch:N}";
        ledger.GetOverdueAsync(default, default, default).ReturnsForAnyArgs(
            _ => throw new InvalidOperationException("Redis is down"),
            _ => Task.FromResult<IReadOnlyList<string>>([member]));
        await StartLoopAsync();

        time.Advance(TimeSpan.FromSeconds(30));
        await WaitForReadsAsync(1);
        time.Advance(TimeSpan.FromSeconds(30));
        await WaitForReadsAsync(2);

        await Spin.UntilAsync(() => ledger.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IMotionStretchLedger.GetExpectedEndAsync)));

        await ledger.Received(1).GetExpectedEndAsync(Camera, Stretch, Arg.Any<CancellationToken>());
        await probe.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_batch_is_read_from_the_oldest_overdue_member_and_is_bounded()
    {
        await StartLoopAsync();

        time.Advance(TimeSpan.FromSeconds(30));
        await WaitForReadsAsync(1);

        await ledger.Received(1).GetOverdueAsync(
            time.GetUtcNow().AddSeconds(-10), 32, Arg.Any<CancellationToken>());
        await probe.StopAsync(CancellationToken.None);
    }
}
