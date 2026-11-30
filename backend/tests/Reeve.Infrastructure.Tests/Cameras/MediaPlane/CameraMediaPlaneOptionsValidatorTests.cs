using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class CameraMediaPlaneOptionsValidatorTests
{
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static bool Accepts(TimeSpan wait) =>
        new CameraMediaPlaneOptionsValidator(NullLogger<CameraMediaPlaneOptionsValidator>.Instance)
            .Validate(null, new CameraMediaPlaneOptions { PathReadyWait = wait }).Succeeded;

    [Fact]
    public void Accepts_the_default_wait_and_none_at_all()
    {
        new CameraMediaPlaneOptionsValidator(NullLogger<CameraMediaPlaneOptionsValidator>.Instance)
            .Validate(null, new CameraMediaPlaneOptions()).Succeeded.Should().BeTrue();
        Accepts(TimeSpan.Zero).Should().BeTrue();
    }

    [Fact]
    public void Refuses_a_wait_the_viewers_window_cannot_afford()
    {
        Accepts(CameraMediaPlaneOptions.MaxPathReadyWait).Should().BeTrue();
        Accepts(CameraMediaPlaneOptions.MaxPathReadyWait + TimeSpan.FromMilliseconds(1)).Should().BeFalse();
        Accepts(TimeSpan.FromSeconds(-1)).Should().BeFalse();
    }

    [Fact]
    public void Invalid_viewer_stun_entry_warns_with_its_index_without_logging_its_value()
    {
        var logger = new RecordingLogger<CameraMediaPlaneOptionsValidator>();
        var options = new CameraMediaPlaneOptions { ViewerStunUrls = ["stun:valid.example.test:3478", "https://secret.invalid"] };

        new CameraMediaPlaneOptionsValidator(logger).Validate(null, options).Succeeded.Should().BeTrue();

        var warning = logger.Entries.Should().ContainSingle().Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("index 1").And.NotContain("secret").And.NotContain("https");
    }

    [Fact]
    public void Empty_viewer_stun_entry_does_not_warn()
    {
        var logger = new RecordingLogger<CameraMediaPlaneOptionsValidator>();

        new CameraMediaPlaneOptionsValidator(logger)
            .Validate(null, new CameraMediaPlaneOptions { ViewerStunUrls = ["", "  "] }).Succeeded.Should().BeTrue();

        logger.Entries.Should().BeEmpty();
    }
}
