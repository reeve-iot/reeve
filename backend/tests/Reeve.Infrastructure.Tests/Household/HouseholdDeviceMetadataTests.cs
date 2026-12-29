using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HouseholdDeviceMetadataTests : IAsyncDisposable
{
    private static readonly Guid ActorId = Guid.NewGuid();
    private static readonly DateTimeOffset Created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();
    private readonly IDeviceRealtimeNotifier _notifier = Substitute.For<IDeviceRealtimeNotifier>();
    private readonly ReeveDbContext _dbContext = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public HouseholdDeviceMetadataTests()
    {
        _clock.UtcNow.Returns(Created.AddHours(1));
        _authorization.IsDeviceWithinPatScopeAsync(default!, default, default).ReturnsForAnyArgs(true);
        _authorization.GetEffectiveDeviceAccessAsync(default, default, default)
            .ReturnsForAnyArgs(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "role", null));
    }

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    private HouseholdService Service(bool withNotifier = true) => new(
        _dbContext, _authorization, _clock, Options.Create(new BabyMonitorOptions()),
        Reeve.Infrastructure.Tests.Devices.TestSessionLoss.None(), HomeConfigs.Over(_dbContext),
        Substitute.For<ICurrentUserAccessor>(), new FakeLiveDeviceStates(), realtimeNotifier: withNotifier ? _notifier : null);

    private async Task<LogicalDevice> SeedDeviceAsync()
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "light", null, Created);
        var device = new LogicalDevice(Guid.NewGuid(), "light", "Lamp", null, source, Created);
        _dbContext.LogicalDevices.Add(device);
        _dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "brightness", "Brightness", true, null));
        _dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "power", "Power", true, null));
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        return device;
    }

    [Fact]
    public async Task Capability_names_are_stored_matched_case_insensitively_and_cleared_by_a_blank_name()
    {
        var device = await SeedDeviceAsync();
        var service = Service();

        var named = await service.UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest(
            "Lamp", new Dictionary<string, string?> { ["BRIGHTNESS"] = "Dimmer", ["unknown"] = "Ignored" }));
        var cleared = await service.UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest(
            "Lamp", new Dictionary<string, string?> { ["brightness"] = "  " }));

        named.CapabilityFriendlyNames.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string?>("brightness", "Dimmer"));
        cleared.CapabilityFriendlyNames.Should().BeEmpty();
    }

    [Fact]
    public async Task A_capability_name_over_the_limit_is_refused_and_nothing_is_stored()
    {
        var device = await SeedDeviceAsync();

        var act = () => Service().UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest(
            "Lamp", new Dictionary<string, string?> { ["brightness"] = new string('x', 201) }));

        await act.Should().ThrowAsync<ArgumentException>();
        (await _dbContext.AuditEntries.CountAsync()).Should().Be(0);
        (await _dbContext.DeviceCapabilities.AsNoTracking().SingleAsync(c => c.CapabilityKey == "brightness")).FriendlyName.Should().BeNull();
    }

    [Fact]
    public async Task A_capability_name_with_a_control_character_is_refused()
    {
        var device = await SeedDeviceAsync();

        var act = () => Service().UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest(
            "Lamp", new Dictionary<string, string?> { ["brightness"] = "Dim\nmer" }));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Marking_capabilities_critical_lists_them_in_order_and_unmarking_removes_them()
    {
        var device = await SeedDeviceAsync();
        var service = Service();

        var marked = await service.UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest(
            "Lamp", CriticalCapabilities: new Dictionary<string, bool> { ["power"] = true, ["brightness"] = true }));
        var unmarked = await service.UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest(
            "Lamp", CriticalCapabilities: new Dictionary<string, bool> { ["power"] = false }));

        marked.CriticalCapabilities.Should().Equal("brightness", "power");
        unmarked.CriticalCapabilities.Should().Equal("brightness");
    }

    [Fact]
    public async Task A_blank_critical_capability_key_is_refused()
    {
        var device = await SeedDeviceAsync();

        var act = () => Service().UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest(
            "Lamp", CriticalCapabilities: new Dictionary<string, bool> { [" "] = true }));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_critical_change_succeeds_whether_or_not_a_realtime_notifier_is_present()
    {
        var device = await SeedDeviceAsync();
        var request = new UpdateDeviceMetadataRequest(
            "Lamp", CriticalCapabilities: new Dictionary<string, bool> { ["power"] = true });

        var withoutNotifier = await Service(withNotifier: false).UpdateDeviceMetadataAsync(ActorId, device.Id, request);
        var withNotifier = await Service().UpdateDeviceMetadataAsync(
            ActorId, device.Id, request with { CriticalCapabilities = new Dictionary<string, bool> { ["brightness"] = true } });

        withoutNotifier.CriticalCapabilities.Should().Equal("power");
        withNotifier.CriticalCapabilities.Should().Equal("brightness", "power");
        await _notifier.Received(1).NotifyDeviceStateChangedAsync(
            Arg.Is<DeviceStateChangedEvent>(e => e.DeviceId == device.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_freshness_override_is_stored_and_a_non_positive_one_clears_it()
    {
        var device = await SeedDeviceAsync();
        var service = Service();

        var set = await service.UpdateDeviceMetadataAsync(ActorId, device.Id,
            new UpdateDeviceMetadataRequest("Lamp") { FreshnessTtlSecondsOverride = 120 });
        var cleared = await service.UpdateDeviceMetadataAsync(ActorId, device.Id,
            new UpdateDeviceMetadataRequest("Lamp") { FreshnessTtlSecondsOverride = 0 });

        set.FreshnessTtlSecondsOverride.Should().Be(120);
        cleared.FreshnessTtlSecondsOverride.Should().BeNull();
    }

    [Fact]
    public async Task A_caller_who_cannot_view_the_device_is_told_it_does_not_exist()
    {
        var device = await SeedDeviceAsync();
        _authorization.GetEffectiveDeviceAccessAsync(default, default, default)
            .ReturnsForAnyArgs(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), false, false, "role", null));

        var act = () => Service().UpdateDeviceMetadataAsync(ActorId, device.Id, new UpdateDeviceMetadataRequest("Lamp"));

        await act.Should().ThrowAsync<DeviceNotFoundException>();
    }
}
