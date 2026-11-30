using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Application.Devices.Canonical;
using Reeve.Domain.Entities;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CanonicalDeviceStateMediaPlayerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-26T00:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static JsonDocument SerializeLikeSink(CanonicalContracts.CanonicalDevice canonical) =>
        JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);

    private static LogicalDevice BuildDevice(string deviceType, CanonicalContracts.CanonicalDevice canonical)
    {
        var source = new DeviceSource(PluginInstanceId, "ext-1", deviceType, firmwareVersion: "1.0", Now);
        var device = new LogicalDevice(Guid.NewGuid(), deviceType, canonical.FriendlyName, roomId: null, source, Now);
        var state = new DeviceCurrentState(source.Id, JsonDocument.Parse("{}"), Now, Now, SerializeLikeSink(canonical));
        var nav = typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState), BindingFlags.Public | BindingFlags.Instance)!;
        nav.SetValue(source, state);
        return device;
    }

    private static CanonicalContracts.MediaPlayerDevice Media(double? position = null, double? duration = null) =>
        new(Guid.NewGuid(), "cast/uuid", "Living Room TV", Online: true, LastUpdateUtc: null,
            Position: position, Duration: duration);

    [Fact]
    public void Position_and_duration_resolve_as_Number_capabilities()
    {
        var state = CanonicalDeviceStateReader.Read(BuildDevice("MediaPlayer", Media(position: 45.0, duration: 213.0)));

        state.Should().NotBeNull();
        state!.TryGetNumber("mediaplayer.position", out var pos).Should().BeTrue("position was provided");
        pos.Should().Be(45.0);
        state.TryGetNumber("mediaplayer.duration", out var dur).Should().BeTrue("duration was provided");
        dur.Should().Be(213.0);
    }

    [Fact]
    public void Position_absent_when_not_reported()
    {
        var state = CanonicalDeviceStateReader.Read(BuildDevice("MediaPlayer", Media()));

        state.Should().NotBeNull();
        state!.TryGetNumber("mediaplayer.position", out _).Should().BeFalse("Position was null — capability is absent");
    }

    [Fact]
    public void Duration_absent_when_not_reported()
    {
        var state = CanonicalDeviceStateReader.Read(BuildDevice("MediaPlayer", Media(position: 10.0)));

        state.Should().NotBeNull();
        state!.TryGetNumber("mediaplayer.duration", out _).Should().BeFalse("Duration was null — capability is absent");
    }

    [Fact]
    public void Position_zero_resolves_as_Number_not_absent()
    {
        var state = CanonicalDeviceStateReader.Read(BuildDevice("MediaPlayer", Media(position: 0.0, duration: 180.0)));

        state.Should().NotBeNull();
        state!.TryGetNumber("mediaplayer.position", out var pos).Should().BeTrue("position=0 is a valid value, not absent");
        pos.Should().Be(0.0);
    }

    [Fact]
    public void Duration_zero_resolves_as_Number_not_absent()
    {
        var state = CanonicalDeviceStateReader.Read(BuildDevice("MediaPlayer", Media(position: 0.0, duration: 0.0)));

        state.Should().NotBeNull();
        state!.TryGetNumber("mediaplayer.duration", out var dur).Should().BeTrue("duration=0 is a valid value, not absent");
        dur.Should().Be(0.0);
    }
}
