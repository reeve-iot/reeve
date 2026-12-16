using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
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

    private static CameraMediaPlaneOptionsValidator Validator(
        ILogger<CameraMediaPlaneOptionsValidator> logger, params (string Key, string Value)[] settings) =>
        new(
            new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, (string?)setting.Value)))
                .Build(),
            logger);

    private static bool Accepts(TimeSpan wait) =>
        Validator(NullLogger<CameraMediaPlaneOptionsValidator>.Instance)
            .Validate(null, new CameraMediaPlaneOptions { PathReadyWait = wait }).Succeeded;

    [Fact]
    public void Accepts_the_default_wait_and_none_at_all()
    {
        Validator(NullLogger<CameraMediaPlaneOptionsValidator>.Instance)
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

        Validator(logger).Validate(null, options).Succeeded.Should().BeTrue();

        var warning = logger.Entries.Should().ContainSingle().Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("index 1").And.NotContain("secret").And.NotContain("https");
    }

    [Fact]
    public void Empty_viewer_stun_entry_does_not_warn()
    {
        var logger = new RecordingLogger<CameraMediaPlaneOptionsValidator>();

        Validator(logger)
            .Validate(null, new CameraMediaPlaneOptions { ViewerStunUrls = ["", "  "] }).Succeeded.Should().BeTrue();

        logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Cameras:MediaPlane:Enabled", "true")]
    [InlineData("Cameras:MediaPlane:ControlAddress", "http://plane.invalid:9997/")]
    [InlineData("Cameras:MediaPlane:Password", "a-password")]
    [InlineData("Cameras:MediaPlane:Password_FILE", "/run/secrets/plane")]
    [InlineData("Cameras:MediaPlane:IngestSecret_REF", "vault:reeve/plane-ingest")]
    [InlineData("Cameras:MediaPlane:IngestSecret", "a-secret")]
    [InlineData("Cameras:MediaPlane:PlaneReadTimeout", "00:00:12")]
    [InlineData("Cameras:MediaPlane:WhepWait", "00:00:16")]
    [InlineData("Cameras:MediaPlane:EncoderHardware", "vaapi")]
    public void Refuses_a_setting_of_the_plane_reeve_now_deploys_itself(string key, string value)
    {
        var result = Validator(NullLogger<CameraMediaPlaneOptionsValidator>.Instance, (key, value))
            .Validate(null, new CameraMediaPlaneOptions());

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(key).And.Contain("Integrations > Media Plane").And.NotContain(value);
    }

    [Fact]
    public void Names_every_leftover_setting_in_one_refusal()
    {
        var result = Validator(
                NullLogger<CameraMediaPlaneOptionsValidator>.Instance,
                ("Cameras:MediaPlane:Enabled", "true"),
                ("Cameras:MediaPlane:Username", "reeve"))
            .Validate(null, new CameraMediaPlaneOptions());

        result.Failures.Should().ContainSingle().Which.Should()
            .Contain("Cameras:MediaPlane:Enabled, Cameras:MediaPlane:Username are not read");
    }

    [Fact]
    public void Accepts_the_settings_it_still_reads()
    {
        Validator(
                NullLogger<CameraMediaPlaneOptionsValidator>.Instance,
                ("Cameras:MediaPlane:IngestAddress", "http://reeve.invalid:8080/"),
                ("Cameras:MediaPlane:IngestCapacity", "8"),
                ("Cameras:MediaPlane:ViewerStunUrls:0", "stun:stun.example.test:3478"))
            .Validate(null, new CameraMediaPlaneOptions())
            .Succeeded.Should().BeTrue();
    }
}
