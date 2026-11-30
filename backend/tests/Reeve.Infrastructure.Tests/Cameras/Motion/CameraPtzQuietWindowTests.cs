using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraPtzQuietWindowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-03T21:00:00Z");

    private static (CameraPtzQuietWindow Window, RecordingStore Store) Build(int quietSeconds = 10)
    {
        var store = new RecordingStore();
        var window = new CameraPtzQuietWindow(
            store, Options.Create(new CameraMotionOptions { PtzQuietSeconds = quietSeconds }), new ManualTimeProvider(Now), NullLogger<CameraPtzQuietWindow>.Instance);
        return (window, store);
    }

    [Fact]
    public async Task A_report_of_a_move_a_moment_ago_opens_the_window_at_that_moment()
    {
        var (window, store) = Build();
        var camera = Guid.NewGuid();

        await window.SignalAsync(camera, Now.AddSeconds(-3), default);

        store.Signals.Should().ContainSingle().Which.Should().Be((camera, Now.AddSeconds(-3), Now.AddSeconds(10)));
    }

    [Fact]
    public async Task A_report_dated_after_now_opens_the_window_now()
    {
        var (window, store) = Build();

        await window.SignalAsync(Guid.NewGuid(), Now.AddSeconds(5), default);

        store.Signals.Single().From.Should().Be(Now);
    }

    [Fact]
    public async Task A_command_signal_opens_the_window_now()
    {
        var (window, store) = Build();

        await window.SignalAsync(Guid.NewGuid(), default);

        store.Signals.Single().Should().Match<(Guid, DateTimeOffset From, DateTimeOffset Until)>(s => s.From == Now && s.Until == Now.AddSeconds(10));
    }

    [Fact]
    public async Task A_window_turned_off_by_configuration_writes_nothing()
    {
        var (window, store) = Build(quietSeconds: 0);

        await window.SignalAsync(Guid.NewGuid(), Now, default);

        store.Signals.Should().BeEmpty();
    }

    private sealed class RecordingStore : IMotionStretchStore
    {
        public List<(Guid Camera, DateTimeOffset From, DateTimeOffset Until)> Signals { get; } = [];

        public Task RecordPtzSignalAsync(Guid cameraId, DateTimeOffset signalAt, DateTimeOffset quietUntil, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Signals.Add((cameraId, signalAt, quietUntil));
            return Task.CompletedTask;
        }

        public Task<PtzQuietWindow?> GetPtzWindowAsync(Guid cameraId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MotionStretchRecord?> StartOrExtendAsync(Guid cameraId, MotionStretchRecord candidate, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ExtendDueAsync(Guid cameraId, Guid stretchId, DateTimeOffset expectedEnd, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
