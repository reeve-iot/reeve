using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceServiceNotificationsTests
{
    private readonly DateTimeOffset _now = new(2026, 4, 26, 20, 0, 0, TimeSpan.Zero);
    private readonly TestClock _clock;
    private readonly ILogicalDeviceRealtimeNotifier _notifier;
    private readonly ILogger<LogicalDeviceService> _logger;
    private readonly ICurrentUserAccessor _currentUserAccessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();

    public LogicalDeviceServiceNotificationsTests()
    {
        _clock = new TestClock(_now);
        _notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        _logger = Substitute.For<ILogger<LogicalDeviceService>>();
        _currentUserAccessor.UserId.Returns(Guid.NewGuid());
        _currentUserAccessor.Principal.Returns((ClaimsPrincipal?)null);
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
        _authorizationService.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { "devices.view", "devices.control", "devices.manage" }));
    }

    [Fact]
    public async Task MergeAsync_publishes_changed_for_target_and_removed_for_source()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_publishes_changed_for_target_and_removed_for_source));
        var service = CreateService(dbContext);

        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, CreateSource("s1"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(sourceId, "Light", "Source", null, CreateSource("s2"), _now));
        await dbContext.SaveChangesAsync();

        await service.MergeAsync(targetId, sourceId);

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == targetId),
            Arg.Any<CancellationToken>());

        await _notifier.Received(1).NotifyLogicalDeviceRemovedAsync(
            Arg.Is<LogicalDeviceRemovedEvent>(e => e.LogicalDeviceId == sourceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DetachSourceAsync_publishes_changed_for_both_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DetachSourceAsync_publishes_changed_for_both_devices));
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var s1 = CreateSource("ext-1");
        var s2 = CreateSource("ext-2");
        var device = new LogicalDevice(id, "Light", "Multi", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var result = await service.DetachSourceAsync(id, s2.Id);

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == id),
            Arg.Any<CancellationToken>());

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == result.NewLogicalDeviceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PromotePrimaryAsync_publishes_changed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(PromotePrimaryAsync_publishes_changed));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        await service.PromotePrimaryAsync(id, s2.Id);

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetFailoverPolicyAsync_publishes_changed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetFailoverPolicyAsync_publishes_changed));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        await service.SetFailoverPolicyAsync(id, Reeve.Contracts.Devices.FailoverPolicy.Sticky);

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReorderPrioritiesAsync_publishes_changed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ReorderPrioritiesAsync_publishes_changed));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        await service.ReorderPrioritiesAsync(id, new[] { s2.Id, s1.Id });

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenameAsync_publishes_changed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RenameAsync_publishes_changed));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Old", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        await service.RenameAsync(id, "New Name");

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AssignRoomAsync_publishes_changed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(AssignRoomAsync_publishes_changed));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var homeId = Guid.NewGuid();
        dbContext.SeedHome(homeId);
        dbContext.Rooms.Add(new Room(roomId, homeId, "Kitchen", 0, null, _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        await service.AssignRoomAsync(id, roomId);

        await _notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetActiveSourceAsync_publishes_active_source_changed_only_when_changed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetActiveSourceAsync_publishes_active_source_changed_only_when_changed));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        device.SelectActiveSource(_now);
        device.LastActiveSourceId.Should().Be(s1.Id);
        await dbContext.SaveChangesAsync();

        await service.GetActiveSourceAsync(id);
        await _notifier.DidNotReceiveWithAnyArgs().NotifyActiveSourceChangedAsync(default!);

        device.RecordSourceHealth(s1.Id, Reeve.Domain.Entities.SourceHealth.Offline, _now);
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();
        _notifier.ClearReceivedCalls();

        await service.GetActiveSourceAsync(id);

        await _notifier.Received(1).NotifyActiveSourceChangedAsync(
            Arg.Is<LogicalDeviceActiveSourceChangedEvent>(e => e.LogicalDeviceId == id && e.ActiveSourceId == s2.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MergeAsync_failure_does_not_publish()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_failure_does_not_publish));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();

        var act = () => service.MergeAsync(id, id);

        await act.Should().ThrowAsync<LogicalDeviceMergeRejectedException>();
        await _notifier.DidNotReceiveWithAnyArgs().NotifyLogicalDeviceChangedAsync(default!);
        await _notifier.DidNotReceiveWithAnyArgs().NotifyLogicalDeviceRemovedAsync(default!);
    }

    [Fact]
    public async Task Notifier_throwing_does_not_fail_operation()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Notifier_throwing_does_not_fail_operation));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Old", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        _notifier.NotifyLogicalDeviceChangedAsync(Arg.Any<LogicalDeviceChangedEvent>(), Arg.Any<CancellationToken>())
            .Throws(new Exception("SignalR failure"));

        var act = () => service.RenameAsync(id, "New Name");

        await act.Should().NotThrowAsync();
        _logger.ReceivedWithAnyArgs().LogWarning(default!);
    }

    private LogicalDeviceService CreateService(ReeveDbContext dbContext)
    {
        return new LogicalDeviceService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            _clock,
            _notifier,
            _logger,
            _currentUserAccessor,
            _authorizationService,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), global::NSubstitute.Substitute.For<global::Reeve.Cluster.IChangeLog>());
    }

    private static DeviceSource CreateSource(string extId = "ext-1", string deviceType = "Light")
        => new(Guid.NewGuid(), extId, deviceType, "1.0.0", DateTimeOffset.UtcNow);
}
