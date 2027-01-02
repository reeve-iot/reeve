using Reeve.Application.Devices;
using System.Linq.Expressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceEventLogQueryServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid CallerId = Guid.NewGuid();

    private readonly ReeveDbContext _dbContext;
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();
    private readonly ICurrentUserAccessor _caller = Substitute.For<ICurrentUserAccessor>();
    private readonly DeviceEventLogQueryService _sut;

    public DeviceEventLogQueryServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _dbContext = new ReeveDbContext(options);

        _authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));

        _caller.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        _sut = new DeviceEventLogQueryService(_dbContext, _authorization, _caller);
    }

    private void AccessibleFilter(Expression<Func<LogicalDevice, bool>> filter) =>
        _authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(filter));

    private static DeviceEventLog Event(
        Guid deviceId, string type, DateTimeOffset at, int? buttonIndex = null, string? sceneId = null, string? raw = null,
        string? objectClass = null, string? zone = null, double? confidence = null, string? chimeSound = null) =>
        new(Guid.NewGuid(), deviceId, at, type, buttonIndex, clickCount: null, sceneId, raw,
            objectClass, zone, confidence, chimeSound);

    private async Task SeedAsync(params DeviceEventLog[] events)
    {
        foreach (var deviceId in events.Select(e => e.LogicalDeviceId).Distinct())
        {
            if (await _dbContext.LogicalDevices.AnyAsync(d => d.Id == deviceId)) continue;
            var source = new DeviceSource(Guid.NewGuid(), $"ext-{deviceId:N}", "Switch", "1.0", Now);
            _dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Switch", $"Device {deviceId:N}", roomId: null, source, Now));
        }

        _dbContext.DeviceEventLogs.AddRange(events);
        await _dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetRecentEventsAsync_returns_events_most_recent_first()
    {
        var device = Guid.NewGuid();
        await SeedAsync(
            Event(device, "button.singleClick", Now),
            Event(device, "button.doubleClick", Now.AddMinutes(2)),
            Event(device, "button.hold", Now.AddMinutes(1)));

        var result = await _sut.GetRecentEventsAsync(CallerId);

        result.Select(e => e.EventType).Should().ContainInOrder("button.doubleClick", "button.hold", "button.singleClick");
    }

    [Theory]
    [InlineData(null, "dial.rotated", "dial.rotated")]
    [InlineData(RotationFilter.Exclude, "button.singleClick")]
    public async Task Rotations_are_filtered_only_on_request_and_before_the_limit_applies(RotationFilter? rotations, params string[] expected)
    {
        var device = Guid.NewGuid();
        await SeedAsync(
            Event(device, "button.singleClick", Now),
            Event(device, "dial.rotated", Now.AddMinutes(1)),
            Event(device, "dial.rotated", Now.AddMinutes(2)),
            Event(device, "button.hold", Now.AddMinutes(-1)));

        var result = await _sut.GetRecentEventsAsync(CallerId, limit: 2, rotations: rotations);

        result.Select(e => e.EventType).Should().Equal(rotations == RotationFilter.Exclude ? [.. expected, "button.hold"] : expected);
    }

    [Fact]
    public async Task Events_of_one_device_are_only_its_own_and_only_for_who_may_see_it()
    {
        var shown = Guid.NewGuid();
        var hidden = Guid.NewGuid();
        await SeedAsync(
            Event(shown, "button.singleClick", Now),
            Event(hidden, "button.hold", Now.AddMinutes(1)));
        AccessibleFilter(device => device.Id == shown);

        (await _sut.GetRecentEventsAsync(CallerId, shown)).Select(e => e.EventType).Should().Equal("button.singleClick");
        (await _sut.GetRecentEventsAsync(CallerId, hidden)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_scoped_token_reads_only_the_events_of_its_devices_even_when_it_names_another()
    {
        var inScope = Guid.NewGuid();
        var outOfScope = Guid.NewGuid();
        await SeedAsync(
            Event(inScope, "button.singleClick", Now),
            Event(outOfScope, "button.singleClick", Now.AddMinutes(1)));
        var token = new System.Security.Claims.ClaimsPrincipal();
        _caller.Principal.Returns(token);
        _authorization.FilterDevicesWithinPatScopeAsync(token, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)call.ArgAt<IReadOnlyCollection<Guid>>(1).Where(id => id == inScope).ToHashSet());

        var all = await _sut.GetRecentEventsAsync(CallerId);
        var named = await _sut.GetRecentEventsAsync(CallerId, outOfScope);

        all.Select(e => e.DeviceId).Should().Equal(inScope);
        named.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRecentEventsAsync_filters_by_deviceId()
    {
        var deviceA = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        await SeedAsync(
            Event(deviceA, "button.singleClick", Now),
            Event(deviceB, "button.singleClick", Now.AddMinutes(1)),
            Event(deviceA, "sceneController.scene", Now.AddMinutes(2), sceneId: "movie"));

        var result = await _sut.GetRecentEventsAsync(CallerId, deviceId: deviceA);

        result.Should().HaveCount(2);
        result.Should().NotBeEmpty().And.OnlyContain(e => e.DeviceId == deviceA);
        result.Should().Contain(e => e.EventType == "sceneController.scene" && e.SceneId == "movie");
    }

    [Fact]
    public async Task GetRecentEventsAsync_projects_the_camera_detection_fields()
    {
        var device = Guid.NewGuid();
        await SeedAsync(
            Event(device, "camera.objectDetected", Now, objectClass: "person", zone: "driveway", confidence: 0.92),
            Event(device, "camera.chimePlayed", Now.AddMinutes(1), chimeSound: "westminster"));

        var result = await _sut.GetRecentEventsAsync(CallerId, deviceId: device);

        var detection = result.Single(e => e.EventType == "camera.objectDetected");
        detection.ObjectClass.Should().Be("person");
        detection.Zone.Should().Be("driveway");
        detection.Confidence.Should().Be(0.92);
        detection.ChimeSound.Should().BeNull();

        var chime = result.Single(e => e.EventType == "camera.chimePlayed");
        chime.ChimeSound.Should().Be("westminster");
        chime.ObjectClass.Should().BeNull();
        chime.Zone.Should().BeNull();
        chime.Confidence.Should().BeNull();
    }

    [Fact]
    public async Task GetRecentEventsAsync_respects_the_limit_returning_the_newest_rows()
    {
        var device = Guid.NewGuid();
        await SeedAsync(Enumerable.Range(0, 5)
            .Select(i => Event(device, "button.singleClick", Now.AddMinutes(i), buttonIndex: i))
            .ToArray());

        var result = await _sut.GetRecentEventsAsync(CallerId, limit: 2);

        result.Should().HaveCount(2);
        result.Select(e => e.ButtonIndex).Should().ContainInOrder(4, 3);
    }

    [Fact]
    public async Task GetRecentEventsAsync_treats_a_nonpositive_limit_as_the_default()
    {
        var device = Guid.NewGuid();
        await SeedAsync(Enumerable.Range(0, 3)
            .Select(i => Event(device, "button.singleClick", Now.AddMinutes(i)))
            .ToArray());

        var result = await _sut.GetRecentEventsAsync(CallerId, limit: 0);

        result.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetRecentEventsAsync_returns_empty_when_no_events_exist()
    {
        var result = await _sut.GetRecentEventsAsync(CallerId, deviceId: Guid.NewGuid());

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRecentEventsAsync_excludes_events_of_a_device_the_user_cannot_access()
    {
        var hidden = Guid.NewGuid();
        var visible = Guid.NewGuid();
        await SeedAsync(
            Event(hidden, "button.singleClick", Now),
            Event(visible, "button.doubleClick", Now.AddMinutes(1)));

        AccessibleFilter(d => d.Id != hidden);

        var result = await _sut.GetRecentEventsAsync(CallerId);

        result.Should().NotBeEmpty().And.OnlyContain(e => e.DeviceId == visible);
        result.Should().NotContain(e => e.DeviceId == hidden);
    }

    [Fact]
    public async Task GetRecentEventsAsync_returns_empty_for_a_specific_device_the_user_cannot_access()
    {
        var hidden = Guid.NewGuid();
        await SeedAsync(Event(hidden, "button.singleClick", Now));

        AccessibleFilter(d => d.Id != hidden);

        var result = await _sut.GetRecentEventsAsync(CallerId, deviceId: hidden);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRecentEventsAsync_returns_events_for_an_accessible_device()
    {
        var deviceA = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        await SeedAsync(
            Event(deviceA, "button.singleClick", Now),
            Event(deviceB, "button.singleClick", Now.AddMinutes(1)));

        AccessibleFilter(d => d.Id == deviceA);

        var result = await _sut.GetRecentEventsAsync(CallerId, deviceId: deviceA);

        result.Should().ContainSingle(e => e.DeviceId == deviceA);
    }

    public void Dispose() => _dbContext.Dispose();
}
