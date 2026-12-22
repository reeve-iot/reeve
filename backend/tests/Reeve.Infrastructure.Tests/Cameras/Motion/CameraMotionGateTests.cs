using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraMotionGateTests
{
    private static readonly DateTimeOffset Observed = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Camera = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private readonly FakeMotionCluster cluster = new();
    private readonly WarningLog logger = new();
    private readonly CameraMotionGate gate;

    public CameraMotionGateTests() => gate = new CameraMotionGate(cluster, logger);

    [Fact]
    public async Task A_heartbeat_reaches_the_grain_of_its_camera_with_the_observed_time()
    {
        await gate.OnHeartbeatAsync(Camera, DeviceTypes.Camera, Observed, CancellationToken.None);

        await cluster.Of(Camera).Received(1).HeartbeatAsync(Observed);
    }

    [Fact]
    public async Task A_device_that_is_not_a_camera_is_refused_and_named_once()
    {
        await gate.OnHeartbeatAsync(Camera, DeviceTypes.Light, Observed, CancellationToken.None);
        await gate.OnHeartbeatAsync(Camera, DeviceTypes.Light, Observed, CancellationToken.None);

        await cluster.Of(Camera).DidNotReceiveWithAnyArgs().HeartbeatAsync(default);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(DeviceTypes.Light);
    }

    [Fact]
    public async Task A_grain_that_does_not_answer_drops_the_heartbeat_and_is_logged_once_per_outage()
    {
        cluster.Of(Camera).HeartbeatAsync(Arg.Any<DateTimeOffset?>()).ThrowsAsync(new TimeoutException());
        await gate.OnHeartbeatAsync(Camera, DeviceTypes.Camera, Observed, CancellationToken.None);
        await gate.OnHeartbeatAsync(Camera, DeviceTypes.Camera, Observed, CancellationToken.None);
        logger.Warnings.Should().HaveCount(1);

        cluster.Of(Camera).HeartbeatAsync(Arg.Any<DateTimeOffset?>()).Returns(Task.CompletedTask);
        await gate.OnHeartbeatAsync(Camera, DeviceTypes.Camera, Observed, CancellationToken.None);
        cluster.Of(Camera).HeartbeatAsync(Arg.Any<DateTimeOffset?>()).ThrowsAsync(new TimeoutException());
        await gate.OnHeartbeatAsync(Camera, DeviceTypes.Camera, Observed, CancellationToken.None);

        logger.Warnings.Should().HaveCount(2);
    }

    private sealed class WarningLog : ILogger<CameraMotionGate>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
