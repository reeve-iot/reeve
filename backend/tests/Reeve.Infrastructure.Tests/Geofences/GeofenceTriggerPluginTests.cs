using Microsoft.Extensions.Logging;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Geofences;

public class GeofenceTriggerPluginTests
{
    private readonly IUserLocationFeed _locationFeed = Substitute.For<IUserLocationFeed>();
    private readonly ILogger<GeofenceTriggerPlugin> _logger = Substitute.For<ILogger<GeofenceTriggerPlugin>>();
    private readonly TriggerContext _context;
    private readonly Guid _ownerId = Guid.NewGuid();
    private bool _fired;

    public GeofenceTriggerPluginTests()
    {
        _context = new TriggerContext(_ownerId, (_, _, ct) =>
        {
            _fired = true;
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task StartAsync_ShouldSubscribeToFeed()
    {
        var plugin = new GeofenceTriggerPlugin(_locationFeed, new Dictionary<string, string>(), GeofenceEventType.Enter, _logger);

        await plugin.StartAsync(_context, CancellationToken.None);

        _locationFeed.Received(1).Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>());
    }

    [Fact]
    public async Task OnLocationChanged_WithMatchingGeofenceEnter_ShouldFire()
    {
        var geofenceId = Guid.NewGuid();
        var config = new Dictionary<string, string> { ["geofenceId"] = geofenceId.ToString() };
        var plugin = new GeofenceTriggerPlugin(_locationFeed, config, GeofenceEventType.Enter, _logger);

        Func<UserLocationSnapshot, CancellationToken, Task>? handler = null;
        _locationFeed.When(f => f.Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>()))
                     .Do(call => handler = call.Arg<Func<UserLocationSnapshot, CancellationToken, Task>>());

        await plugin.StartAsync(_context, CancellationToken.None);

        var snapshot = new UserLocationSnapshot(
            _ownerId, 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null,
            new[] { new GeofenceEvent(geofenceId, "Work", GeofenceEventType.Enter) });

        await handler!(snapshot, CancellationToken.None);

        _fired.Should().BeTrue();
    }

    [Fact]
    public async Task OnLocationChanged_WithMatchingGeofenceLeave_ShouldFire()
    {
        var geofenceId = Guid.NewGuid();
        var config = new Dictionary<string, string> { ["geofenceId"] = geofenceId.ToString() };
        var plugin = new GeofenceTriggerPlugin(_locationFeed, config, GeofenceEventType.Leave, _logger);

        Func<UserLocationSnapshot, CancellationToken, Task>? handler = null;
        _locationFeed.When(f => f.Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>()))
                     .Do(call => handler = call.Arg<Func<UserLocationSnapshot, CancellationToken, Task>>());

        await plugin.StartAsync(_context, CancellationToken.None);

        var snapshot = new UserLocationSnapshot(
            _ownerId, 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null,
            new[] { new GeofenceEvent(geofenceId, "Work", GeofenceEventType.Leave) });

        await handler!(snapshot, CancellationToken.None);

        _fired.Should().BeTrue();
    }

    [Fact]
    public async Task OnLocationChanged_WithDifferentGeofence_ShouldNotFire()
    {
        var geofenceId = Guid.NewGuid();
        var config = new Dictionary<string, string> { ["geofenceId"] = geofenceId.ToString() };
        var plugin = new GeofenceTriggerPlugin(_locationFeed, config, GeofenceEventType.Enter, _logger);

        Func<UserLocationSnapshot, CancellationToken, Task>? handler = null;
        _locationFeed.When(f => f.Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>()))
                     .Do(call => handler = call.Arg<Func<UserLocationSnapshot, CancellationToken, Task>>());

        await plugin.StartAsync(_context, CancellationToken.None);

        var snapshot = new UserLocationSnapshot(
            _ownerId, 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null,
            new[] { new GeofenceEvent(Guid.NewGuid(), "Other", GeofenceEventType.Enter) });

        await handler!(snapshot, CancellationToken.None);

        _fired.Should().BeFalse();
    }

    [Fact]
    public async Task OnLocationChanged_WithEmptyConfig_ShouldFireForAnyGeofence()
    {
        var plugin = new GeofenceTriggerPlugin(_locationFeed, new Dictionary<string, string>(), GeofenceEventType.Enter, _logger);

        Func<UserLocationSnapshot, CancellationToken, Task>? handler = null;
        _locationFeed.When(f => f.Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>()))
                     .Do(call => handler = call.Arg<Func<UserLocationSnapshot, CancellationToken, Task>>());

        await plugin.StartAsync(_context, CancellationToken.None);

        var snapshot = new UserLocationSnapshot(
            _ownerId, 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null,
            new[] { new GeofenceEvent(Guid.NewGuid(), "Any", GeofenceEventType.Enter) });

        await handler!(snapshot, CancellationToken.None);

        _fired.Should().BeTrue();
    }

    [Fact]
    public async Task OnLocationChanged_WithMatchingUserId_ShouldFire()
    {
        var geofenceId = Guid.NewGuid();
        var config = new Dictionary<string, string> { ["userId"] = _ownerId.ToString() };
        var plugin = new GeofenceTriggerPlugin(_locationFeed, config, GeofenceEventType.Enter, _logger);

        Func<UserLocationSnapshot, CancellationToken, Task>? handler = null;
        _locationFeed.When(f => f.Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>()))
                     .Do(call => handler = call.Arg<Func<UserLocationSnapshot, CancellationToken, Task>>());

        await plugin.StartAsync(_context, CancellationToken.None);

        var snapshot = new UserLocationSnapshot(
            _ownerId, 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null,
            new[] { new GeofenceEvent(geofenceId, "Any", GeofenceEventType.Enter) });

        await handler!(snapshot, CancellationToken.None);

        _fired.Should().BeTrue();
    }

    [Fact]
    public async Task OnLocationChanged_WithDifferentUserId_ShouldNotFire()
    {
        var geofenceId = Guid.NewGuid();
        var config = new Dictionary<string, string> { ["userId"] = _ownerId.ToString() };
        var plugin = new GeofenceTriggerPlugin(_locationFeed, config, GeofenceEventType.Enter, _logger);

        Func<UserLocationSnapshot, CancellationToken, Task>? handler = null;
        _locationFeed.When(f => f.Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>()))
                     .Do(call => handler = call.Arg<Func<UserLocationSnapshot, CancellationToken, Task>>());

        await plugin.StartAsync(_context, CancellationToken.None);

        var snapshot = new UserLocationSnapshot(
            Guid.NewGuid(), 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null,
            new[] { new GeofenceEvent(geofenceId, "Any", GeofenceEventType.Enter) });

        await handler!(snapshot, CancellationToken.None);

        _fired.Should().BeFalse();
    }

    [Fact]
    public async Task OnLocationChanged_WithUnauthorizedUserIdConfig_ShouldNotFire()
    {
        var unauthorizedUserId = Guid.NewGuid();
        var geofenceId = Guid.NewGuid();
        var config = new Dictionary<string, string> { ["userId"] = unauthorizedUserId.ToString() };
        var plugin = new GeofenceTriggerPlugin(_locationFeed, config, GeofenceEventType.Enter, _logger);

        Func<UserLocationSnapshot, CancellationToken, Task>? handler = null;
        _locationFeed.When(f => f.Subscribe(Arg.Any<Func<UserLocationSnapshot, CancellationToken, Task>>()))
                     .Do(call => handler = call.Arg<Func<UserLocationSnapshot, CancellationToken, Task>>());

        await plugin.StartAsync(_context, CancellationToken.None);

        var snapshot = new UserLocationSnapshot(
            unauthorizedUserId, 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null,
            new[] { new GeofenceEvent(geofenceId, "Any", GeofenceEventType.Enter) });

        await handler!(snapshot, CancellationToken.None);

        _fired.Should().BeFalse();
    }
}
