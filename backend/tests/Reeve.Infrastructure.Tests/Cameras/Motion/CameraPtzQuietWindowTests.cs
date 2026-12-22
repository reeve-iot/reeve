using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraPtzQuietWindowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-03T21:00:00Z");
    private static readonly Guid Camera = Guid.NewGuid();

    private readonly FakeMotionCluster cluster = new();

    private CameraPtzQuietWindow Window(int quietSeconds = 10) => new(
        cluster, Options.Create(new CameraMotionOptions { PtzQuietSeconds = quietSeconds }), new ManualTimeProvider(Now), NullLogger<CameraPtzQuietWindow>.Instance);

    [Fact]
    public async Task A_reported_move_is_signalled_with_its_time_and_the_configured_quiet_time()
    {
        await Window().SignalAsync(Camera, Now.AddSeconds(-3), CancellationToken.None);

        await cluster.Of(Camera).Received(1).SignalMovedAsync(Now.AddSeconds(-3), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_command_is_signalled_as_a_move_now()
    {
        await Window().SignalAsync(Camera, CancellationToken.None);

        await cluster.Of(Camera).Received(1).SignalMovedAsync(Now, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_window_turned_off_by_configuration_signals_nothing()
    {
        await Window(quietSeconds: 0).SignalAsync(Camera, Now, CancellationToken.None);

        await cluster.Of(Camera).DidNotReceiveWithAnyArgs().SignalMovedAsync(default, default);
    }

    [Fact]
    public async Task A_grain_that_does_not_answer_does_not_fail_the_camera_move()
    {
        cluster.Of(Camera).SignalMovedAsync(Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>()).ThrowsAsync(new TimeoutException());

        var signal = () => Window().SignalAsync(Camera, CancellationToken.None);

        await signal.Should().NotThrowAsync();
    }
}
