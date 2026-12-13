using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DeviceServiceAdditionalTests
{
    private static (InfrastructureDeviceStateFeed Feed, PluginInstanceManager Manager) CreatePluginInfra()
    {
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var typedFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var registry = new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new DiscoveryMatcherIndex([]));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var cache = Substitute.For<IMemoryCache>();
        var redis = Substitute.For<IConnectionMultiplexer>();
        var httpClientFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var dataProtectionProvider = Substitute.For<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
        var auditSink = Substitute.For<Reeve.PluginAbstractions.IPluginAuditSink>();
        var clock = Substitute.For<ISystemClock>();
        var manager = new PluginInstanceManager(
            registry,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            feed,
            typedFeed,
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            scopeFactory,
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            clock,
            NullLogger<PluginInstanceManager>.Instance,
            TestDomainMetrics.Create(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            poolHostRule: FixedPoolHostRule.Never(), assemblyPaths: new InstalledAssemblyPaths(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()), scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance), remotePlugins: Reeve.Tests.Shared.NoRemotePlugins.Lookup);

        return (feed, manager);
    }

    private static User CreateHouseholdMember(ReeveDbContext dbContext, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        dbContext.SaveChanges();
        return user;
    }

    [Fact]
    public async Task GetTypedDevicesAsync_returns_empty_when_no_devices_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_returns_empty_when_no_devices_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetTypedDevicesAsync_returns_devices_accessible_to_household_member()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_returns_devices_accessible_to_household_member));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var device1 = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x001",
            "Living Room Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        var device2 = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x002",
            "Bedroom Switch",
            "Switch",
            null,
            DeviceAvailability.Offline,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().HaveCount(2);
        result.Select(d => d.FriendlyName).Should().Contain(["Living Room Light", "Bedroom Switch"]);
    }

    [Fact]
    public async Task GetTypedDevicesAsync_includes_current_state_data_when_present()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_includes_current_state_data_when_present));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55cc",
            "Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddDeviceState(dbContext, device, JsonSerializer.SerializeToDocument(new { temperature = 21.5 }), clock.UtcNow.AddMinutes(-1), clock.UtcNow.AddMinutes(-1));
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().ContainSingle();
        var summary = result.Single();
        summary.CapturedAtUtc.Should().NotBeNull();
        summary.LastSeenAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task GetTypedDevicesAsync_labels_a_presence_reporter_against_its_own_freshness_window()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_labels_a_presence_reporter_against_its_own_freshness_window));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var reportedAt = clock.UtcNow.AddMinutes(-20);

        var phone = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "phone_11111111-1111-1111-1111-111111111111_default",
            "Alex's Phone",
            "Phone",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddDeviceState(dbContext, phone, JsonSerializer.SerializeToDocument(new { presence = "home" }), reportedAt, reportedAt);

        var light = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x00124b0022aa9911",
            "Hall Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddDeviceState(dbContext, light, JsonSerializer.SerializeToDocument(new { state = "ON" }), reportedAt, reportedAt);
        await dbContext.SaveChangesAsync();

        var byName = (await service.GetTypedDevicesAsync(user.Id)).ToDictionary(d => d.FriendlyName, d => d.Freshness);

        byName["Alex's Phone"].Should().Be("stale", "a phone reporting on a cadence has gone quiet past its presence window");
        byName["Hall Light"].Should().Be("fresh", "an online actuator reports on change and has no silence window");
    }

    [Fact]
    public async Task GetTypedDevicesAsync_includes_room_name_when_device_has_room()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_includes_room_name_when_device_has_room));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var homeId = Guid.NewGuid();
        var home = new Home(homeId, "My Home", clock.UtcNow);
        dbContext.Homes.Add(home);
        var roomId = Guid.NewGuid();
        var room = new Room(roomId, homeId, "Kitchen", 1, null, clock.UtcNow);
        dbContext.Rooms.Add(room);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x003",
            "Kitchen Bulb",
            "Light",
            roomId,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().ContainSingle();
        result.Single().RoomName.Should().Be("Kitchen");
    }

    [Fact]
    public async Task GetTypedDeviceAsync_throws_when_device_not_found()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDeviceAsync_throws_when_device_not_found));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var action = async () => await service.GetTypedDeviceAsync(user.Id, Guid.NewGuid());

        await action.Should().ThrowAsync<DeviceNotFoundException>();
    }

    [Fact]
    public async Task GetTypedDeviceAsync_returns_device_with_capabilities_and_state()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDeviceAsync_returns_device_with_capabilities_and_state));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55dd",
            "Hall Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), deviceId, "state", "State", true, null),
            new DeviceCapability(Guid.NewGuid(), deviceId, "brightness", "Brightness", true, "%"));
        LogicalDeviceTestBuilder.AddDeviceState(dbContext, device, JsonSerializer.SerializeToDocument(new { state = "ON", brightness = 80 }), clock.UtcNow, clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDeviceAsync(user.Id, deviceId);

        result.Should().NotBeNull();
        result.Id.Should().Be(deviceId);
        result.Capabilities.Should().HaveCount(2);
        result.Capabilities.Should().Contain(c => c.CapabilityKey == "state" && c.IsControllable);
        result.Capabilities.Should().Contain(c => c.CapabilityKey == "brightness" && c.Unit == "%");
    }

    [Fact]
    public async Task GetTypedDevicesAsync_returns_empty_when_no_devices_exist_for_member_access()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_returns_empty_when_no_devices_exist_for_member_access));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetTypedDevicesAsync_returns_typed_summary_for_switch_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_returns_typed_summary_for_switch_device));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55ee",
            "Smart Switch",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddDeviceState(dbContext, device, JsonSerializer.SerializeToDocument(new { state = "ON" }), clock.UtcNow, clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().ContainSingle();
        var summary = result.Single();
        summary.DeviceType.Should().Be("Switch");
        summary.Id.Should().Be(deviceId);
    }

    [Fact]
    public async Task GetTypedDevicesAsync_returns_multiple_typed_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_returns_multiple_typed_devices));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x001",
            "Bedroom Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x002",
            "Thermostat",
            "Climate",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x003",
            "Ceiling Fan",
            "Fan",
            null,
            DeviceAvailability.Offline,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().HaveCount(3);
        result.Select(d => d.DeviceType).Should().Contain(["Light", "Climate", "Fan"]);
    }

    [Fact]
    public async Task GetTypedDevicesBulkAsync_returns_typed_details_for_multiple_device_ids()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesBulkAsync_returns_typed_details_for_multiple_device_ids));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var deviceId1 = Guid.NewGuid();
        var deviceId2 = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId1,
            "0x001",
            "Front Door Lock",
            "Lock",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId2,
            "0x002",
            "Garden Cover",
            "Cover",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesBulkAsync(user.Id, [deviceId1, deviceId2]);

        result.Should().HaveCount(2);
        result.Select(d => d.Id).Should().Contain([deviceId1, deviceId2]);
    }

    [Fact]
    public async Task GetTypedDevicesBulkAsync_returns_only_requested_device_ids()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesBulkAsync_returns_only_requested_device_ids));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var requestedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            requestedId,
            "0x001",
            "Smoke Detector",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            otherId,
            "0x002",
            "Motion Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesBulkAsync(user.Id, [requestedId]);

        result.Should().ContainSingle();
        result.Single().Id.Should().Be(requestedId);
    }

    [Fact]
    public async Task GetTypedDevicesBulkAsync_includes_command_log_entries_per_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesBulkAsync_includes_command_log_entries_per_device));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55ff",
            "Fan",
            "Fan",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        var log1 = new DeviceCommandLog(Guid.NewGuid(), deviceId, user.Id, "state", "{\"state\":\"ON\"}", CommandExecutionStatus.Accepted, clock.UtcNow.AddMinutes(-5));
        var log2 = new DeviceCommandLog(Guid.NewGuid(), deviceId, user.Id, "state", "{\"state\":\"OFF\"}", CommandExecutionStatus.Accepted, clock.UtcNow.AddMinutes(-2));
        dbContext.DeviceCommandLogs.AddRange(log1, log2);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesBulkAsync(user.Id, [deviceId]);

        result.Should().ContainSingle();
        result.Single().RecentCommands.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetTypedDevicesBulkAsync_returns_the_newest_twenty_commands_per_device_newest_first()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesBulkAsync_returns_the_newest_twenty_commands_per_device_newest_first));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, new FakeDeviceRealtimeNotifier(), TestDomainMetrics.Create(), Substitute.For<IAuditWriter>(), authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var counts = new[] { 25, 31, 40 };
        var deviceIds = counts.Select(_ => Guid.NewGuid()).ToArray();
        var emptyId = Guid.NewGuid();
        var expected = new Dictionary<Guid, Guid[]>();
        for (var i = 0; i < deviceIds.Length; i++)
        {
            LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceIds[i], $"0x10{i}", $"Fan {i}", "Fan", null, DeviceAvailability.Online, clock.UtcNow);
            var logs = Enumerable.Range(0, counts[i])
                .Select(n => new DeviceCommandLog(Guid.NewGuid(), deviceIds[i], user.Id, "state", $"{{\"n\":{n}}}", CommandExecutionStatus.Accepted, clock.UtcNow.AddMinutes(-n - i * 100)))
                .ToArray();
            expected[deviceIds[i]] = logs.OrderByDescending(l => l.CreatedAtUtc).Take(20).Select(l => l.Id).ToArray();
            dbContext.DeviceCommandLogs.AddRange(logs.OrderBy(l => (l.Id.GetHashCode() & 0x7fffffff) % 7).ThenBy(l => l.Id));
        }
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, emptyId, "0x1ff", "Idle", "Fan", null, DeviceAvailability.Online, clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDevicesBulkAsync(user.Id, [.. deviceIds, emptyId]);

        result.Should().HaveCount(4);
        foreach (var id in deviceIds)
        {
            var commands = result.Single(d => d.Id == id).RecentCommands;
            commands.Select(c => c.Id).Should().Equal(expected[id], "the newest twenty of the device, newest first");
        }
        result.Single(d => d.Id == emptyId).RecentCommands.Should().BeEmpty();

        var repeated = await service.GetTypedDevicesBulkAsync(user.Id, [deviceIds[0], deviceIds[0]]);
        repeated.Should().ContainSingle().Which.RecentCommands.Select(c => c.Id).Should().Equal(expected[deviceIds[0]]);
        (await service.GetTypedDevicesBulkAsync(user.Id, [])).Should().BeEmpty();
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_throws_when_device_not_found()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetDeviceHistoryAsync_throws_when_device_not_found));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var action = async () => await service.GetDeviceHistoryAsync(user.Id, Guid.NewGuid(), new DeviceHistoryQuery());

        await action.Should().ThrowAsync<DeviceNotFoundException>();
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_returns_all_telemetry_when_no_metric_filter()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetDeviceHistoryAsync_returns_all_telemetry_when_no_metric_filter));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa5500",
            "Multi Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.TelemetrySamples.AddRange(
            new TelemetrySample(Guid.NewGuid(), deviceId, clock.UtcNow.AddMinutes(-10), "temperature", 22.0, null, null, "°C", "reported"),
            new TelemetrySample(Guid.NewGuid(), deviceId, clock.UtcNow.AddMinutes(-9), "humidity", 50.0, null, null, "%", "reported"),
            new TelemetrySample(Guid.NewGuid(), deviceId, clock.UtcNow.AddMinutes(-8), "co2", 400.0, null, null, "ppm", "reported"));
        await dbContext.SaveChangesAsync();

        var history = await service.GetDeviceHistoryAsync(user.Id, deviceId, new DeviceHistoryQuery
        {
            FromUtc = clock.UtcNow.AddHours(-1),
            ToUtc = clock.UtcNow,
            Limit = 100
        });

        history.Telemetry.Should().HaveCount(3);
        history.Telemetry.Select(t => t.MetricName).Should().Contain(["temperature", "humidity", "co2"]);
    }

    private sealed class FakeDeviceRealtimeNotifier : IDeviceRealtimeNotifier
    {
        public List<DeviceStateChangedEvent> StateChanges { get; } = [];
        public List<DeviceAvailabilityChangedEvent> AvailabilityChanges { get; } = [];
        public List<DeviceCommandStatusChangedEvent> CommandStatusChanges { get; } = [];

        public Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default)
        {
            StateChanges.Add(payload);
            return Task.CompletedTask;
        }

        public Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default)
        {
            AvailabilityChanges.Add(payload);
            return Task.CompletedTask;
        }

        public Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, CancellationToken cancellationToken = default)
        {
            CommandStatusChanges.Add(payload);
            return Task.CompletedTask;
        }

        public Task NotifyDeviceEventOccurredAsync(Reeve.Contracts.DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
