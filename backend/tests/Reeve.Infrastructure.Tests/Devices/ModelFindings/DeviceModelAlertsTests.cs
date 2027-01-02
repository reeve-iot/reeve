using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class DeviceModelAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private readonly IAlertRegistry registry = Substitute.For<IAlertRegistry>();
    private readonly DeviceModelAlerts sut;

    public DeviceModelAlertsTests()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        sut = new DeviceModelAlerts(registry, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelAlerts>.Instance);
    }

    private static string RehomedHash(Guid id, Guid target) => AlertFingerprint.Create(AlertKindCatalog.All["device.rehomed"],
        new Dictionary<string, string?> { ["deviceId"] = id.ToString("D"), ["targetDeviceId"] = target.ToString("D") }).Hash;

    private const string MeterSentence = "utility meters and dashboard tiles still point at";

    [Fact]
    public async Task A_rehome_raises_a_warning_for_the_device_the_source_left_and_marks_it_not_active_at_once()
    {
        var oldId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var order = new List<string>();
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("raise"); return Task.CompletedTask; });
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("clear:" + call.ArgAt<string>(0)); return Task.FromResult(true); });

        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(oldId, "Lamp", targetId, "Lamp (Switch)", false), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Hash == RehomedHash(oldId, targetId)
            && request.Severity == IssueSeverity.Warning), Arg.Any<int>(), Arg.Any<CancellationToken>());
        order.Should().Equal("raise", "clear:" + RehomedHash(oldId, targetId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_message_names_both_devices_and_mentions_meters_and_tiles_only_when_the_device_was_retired(bool retired)
    {
        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "Lamp", Guid.NewGuid(), "Lamp 2", retired), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.Contains("'Lamp'")
            && request.Payload.Message.Contains("'Lamp 2'")
            && request.Payload.Message.Contains("history, channel labels and critical keys are not carried over")
            && request.Payload.Message.Contains(MeterSentence) == retired), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_device_with_the_same_name_is_not_named_a_second_time(bool retired)
    {
        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "Kitchen", Guid.NewGuid(), "Kitchen", retired), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Payload.Message.Split("'Kitchen'").Length == 2 && request.Payload.Message.Contains(MeterSentence) == retired),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_named_like_a_placeholder_is_not_substituted_twice()
    {
        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "{replacement}", Guid.NewGuid(), "New", false), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.StartsWith("'{replacement}' reported a different device type and moved to 'New'.")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_alert_write_after_a_rehome_does_not_throw()
    {
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("alert store down")));

        var act = () => sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "Lamp", Guid.NewGuid(), "Lamp 2", true), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    private static string ExposureHash(Guid id) => AlertFingerprint.Create(AlertKindCatalog.All["device.exposure_changed"],
        new Dictionary<string, string?> { ["deviceId"] = id.ToString("D") }).Hash;

    private static DeviceExposureAnnouncement Exposure(bool numbersLost, params ExposureAnnotationEntry[] entries) =>
        new(DeviceId, "Hall switch", new ExposureAnnotation(entries, true), numbersLost);

    [Fact]
    public async Task A_bridged_device_whose_endpoints_changed_raises_a_warning_and_marks_it_not_active_at_once()
    {
        var order = new List<string>();
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("raise"); return Task.CompletedTask; });
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("clear:" + call.ArgAt<string>(0)); return Task.FromResult(true); });

        await sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 2, null, ExposureChange.Removed)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Hash == ExposureHash(DeviceId)
            && request.Severity == IssueSeverity.Warning), Arg.Any<int>(), Arg.Any<CancellationToken>());
        order.Should().Equal("raise", "clear:" + ExposureHash(DeviceId));
    }

    [Fact]
    public async Task The_message_counts_only_the_changes_that_break_a_Home_app_routine_and_says_what_they_were()
    {
        await sut.DeviceExposureChangedAsync(Exposure(false,
            new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed), new ExposureAnnotationEntry("switch.channels", 2, null, ExposureChange.Removed),
            new ExposureAnnotationEntry("switch.channels", 3, 4, ExposureChange.ReIdentified), new ExposureAnnotationEntry("switch.channels", 5, null, ExposureChange.ReadOnly),
            new ExposureAnnotationEntry("switch.channels", 6, null, ExposureChange.Added), new ExposureAnnotationEntry("switch.channels", 7, null, ExposureChange.ControllableAgain)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message
            == "'Hall switch' changed 4 Matter endpoints (2 removed, 1 re-identified, 1 read-only); Home-app automations on them may stop working."),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_single_endpoint_is_not_called_endpoints()
    {
        await sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.StartsWith("'Hall switch' changed 1 Matter endpoint (1 removed);")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_that_loses_its_endpoint_numbers_is_told_to_add_itself_again_in_the_Home_app()
    {
        await sut.DeviceExposureChangedAsync(Exposure(true, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.ReIdentified)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.EndsWith(
            "Re-add this device in Google Home or Apple Home; room, name and routines are not carried over.")), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_named_like_a_placeholder_is_not_substituted_twice_in_the_exposure_message()
    {
        await sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed)) with { DeviceName = "{n} {summary}" },
            CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.StartsWith("'{n} {summary}' changed 1 Matter endpoint")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_alert_write_after_an_exposure_change_does_not_throw()
    {
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("alert store down")));

        var act = () => sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed)), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }
}
