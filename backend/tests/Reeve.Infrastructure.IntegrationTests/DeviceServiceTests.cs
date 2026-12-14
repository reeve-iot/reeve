using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Caching.Memory;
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
using Reeve.PluginAbstractions;
using Reeve.Contracts.Devices.Canonical;
using StackExchange.Redis;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DeviceServiceTests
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
            Substitute.For<ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            TestDomainMetrics.Create(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            poolHostRule: FixedPoolHostRule.Never(), assemblyPaths: new InstalledAssemblyPaths(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()), scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance), remotePlugins: Reeve.Tests.Shared.NoRemotePlugins.Lookup);

        return (feed, manager);
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_filters_telemetry_by_metric_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetDeviceHistoryAsync_filters_telemetry_by_metric_name));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x00124b0022aa55bb",
            "Hall Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.TelemetrySamples.AddRange(
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-5), "temperature", 20.2, null, null, "°C", "reported"),
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-4), "humidity", 45, null, null, "%", "reported"),
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-3), "temperature", 20.7, null, null, "°C", "reported"));
        dbContext.DeviceStateEvents.Add(new DeviceStateEvent(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-2), "state", "OFF", "ON", "zigbee2mqtt.state"));
        await dbContext.SaveChangesAsync();

        var history = await service.GetDeviceHistoryAsync(
            user.Id,
            device.Id,
            new DeviceHistoryQuery
            {
                MetricName = "temperature",
                FromUtc = clock.UtcNow.AddHours(-1),
                ToUtc = clock.UtcNow,
                Limit = 10
            });

        history.Telemetry.Should().HaveCount(2);
        history.Telemetry.Select(entity => entity.MetricName).Should().NotBeEmpty().And.OnlyContain(metric => metric == "temperature");
        history.StateEvents.Should().ContainSingle();
    }

    [Fact]
    public async Task The_sdk_facade_answers_reads_as_records_and_hides_a_device_from_a_caller_who_may_not_view_it()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_sdk_facade_answers_reads_as_records_and_hides_a_device_from_a_caller_who_may_not_view_it));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, new FakeDeviceRealtimeNotifier(), TestDomainMetrics.Create(), Substitute.For<IAuditWriter>(), authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        Reeve.PluginAbstractions.Devices.IDeviceService sdk = service;
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, Guid.NewGuid(), "0x00124b0022aa55bd", "Hall Sensor", "Sensor", null, DeviceAvailability.Online, clock.UtcNow);
        dbContext.TelemetrySamples.AddRange(
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-5), "temperature", 20.2, null, null, "C", "reported"),
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-4), "humidity", 45, null, null, "%", "reported"));
        await dbContext.SaveChangesAsync();
        var window = new Reeve.Contracts.Devices.DeviceHistoryFilter { FromUtc = clock.UtcNow.AddHours(-1), ToUtc = clock.UtcNow, Limit = 10 };

        var listed = await sdk.GetTypedDevicesAsync(user.Id);
        var detail = await sdk.GetTypedDeviceAsync(user.Id, device.Id);
        var bulk = await sdk.GetTypedDevicesBulkAsync(user.Id, [device.Id]);
        var humidity = await sdk.GetDeviceHistoryAsync(user.Id, device.Id, window with { MetricName = "humidity" });
        var everything = await sdk.GetDeviceHistoryAsync(user.Id, device.Id, window);

        listed.Should().ContainSingle(entry => entry.Id == device.Id && entry.FriendlyName == "Hall Sensor" && entry.SourceId == "0x00124b0022aa55bd");
        detail.Id.Should().Be(device.Id);
        detail.FriendlyName.Should().Be("Hall Sensor");
        bulk.Should().ContainSingle(entry => entry.Id == device.Id);
        humidity.DeviceId.Should().Be(device.Id);
        humidity.Telemetry.Should().ContainSingle().Which.MetricName.Should().Be("humidity");
        everything.Telemetry.Should().HaveCount(2);

        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(user.Id, device.Id, DeviceAccessOverrideMode.Hidden, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        (await sdk.GetTypedDevicesAsync(user.Id)).Should().NotContain(entry => entry.Id == device.Id);
        (await sdk.GetTypedDevicesBulkAsync(user.Id, [device.Id])).Should().BeEmpty();
        var readDetail = () => sdk.GetTypedDeviceAsync(user.Id, device.Id);
        var readHistory = () => sdk.GetDeviceHistoryAsync(user.Id, device.Id, window);
        await readDetail.Should().ThrowAsync<DeviceNotFoundException>();
        await readHistory.Should().ThrowAsync<DeviceNotFoundException>();
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_matches_a_camel_case_metric_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetDeviceHistoryAsync_matches_a_camel_case_metric_name));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x00124b0022aa55bc",
            "Planter",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.TelemetrySamples.AddRange(
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-5), "sensor.soilMoisture", 34, null, null, "percent", "normal"),
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-4), "sensor.temperature", 20.2, null, null, "celsius", "normal"),
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-3), "sensor.soilMoisture", 31, null, null, "percent", "normal"));
        await dbContext.SaveChangesAsync();

        var history = await service.GetDeviceHistoryAsync(
            user.Id,
            device.Id,
            new DeviceHistoryQuery
            {
                MetricName = "sensor.soilMoisture",
                FromUtc = clock.UtcNow.AddHours(-1),
                ToUtc = clock.UtcNow,
                Limit = 10
            });

        history.Telemetry.Should().HaveCount(2);
        history.Telemetry.Select(entity => entity.MetricName).Should().NotBeEmpty().And.OnlyContain(metric => metric == "sensor.soilMoisture");
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_still_tolerates_a_mixed_case_request_for_a_lowercase_metric()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetDeviceHistoryAsync_still_tolerates_a_mixed_case_request_for_a_lowercase_metric));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0x00124b0022aa55bd",
            "Raw Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.TelemetrySamples.Add(
            new TelemetrySample(Guid.NewGuid(), device.Id, clock.UtcNow.AddMinutes(-5), "temperature", 19.4, null, null, "°C", "reported"));
        await dbContext.SaveChangesAsync();

        var history = await service.GetDeviceHistoryAsync(
            user.Id,
            device.Id,
            new DeviceHistoryQuery
            {
                MetricName = "Temperature",
                FromUtc = clock.UtcNow.AddHours(-1),
                ToUtc = clock.UtcNow,
                Limit = 10
            });

        history.Telemetry.Should().ContainSingle();
    }

    [Fact]
    public async Task SetRawPropertiesAsync_forwards_raw_properties_to_plugin_unchanged()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetRawPropertiesAsync_forwards_raw_properties_to_plugin_unchanged));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 8, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var manager = Substitute.For<IPluginInstanceManager>();
        var plugin = new RecordingRawInputPlugin();
        var instanceId = Guid.NewGuid();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55bb",
            "Vendor Gadget",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow,
            pluginInstanceId: instanceId);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "vendor.raw_mode", "Raw Mode", true, null));
        await dbContext.SaveChangesAsync();

        using var rawValue = JsonDocument.Parse("\"turbo\"");
        await service.SetRawPropertiesAsync(
            user.Id,
            deviceId,
            new Dictionary<string, JsonElement> { ["vendor.raw_mode"] = rawValue.RootElement.Clone() });

        plugin.ReceivedPayloads.Should().ContainSingle();
        var (sourceId, commandName, payloadJson) = plugin.ReceivedPayloads.Single();
        sourceId.Should().Be("0x00124b0022aa55bb");
        commandName.Should().Be("vendor.raw_mode");
        using var dispatched = JsonDocument.Parse(payloadJson);
        dispatched.RootElement.GetProperty("vendor.raw_mode").GetString().Should().Be("turbo");

        dbContext.DeviceCommandLogs.Should().ContainSingle(entity =>
            entity.LogicalDeviceId == deviceId && entity.Status == CommandExecutionStatus.Accepted);
    }

    [Fact]
    public async Task SetRawPropertiesAsync_rejects_overlong_string_value()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetRawPropertiesAsync_rejects_overlong_string_value));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 8, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        manager.GetInputPlugin(instanceId).Returns(new RecordingRawInputPlugin());
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0x00124b0022aa55cc", "Vendor Gadget", "Switch", null,
            DeviceAvailability.Online, clock.UtcNow, pluginInstanceId: instanceId);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "vendor.raw_mode", "Raw Mode", true, null));
        await dbContext.SaveChangesAsync();

        var overlong = new string('a', 70_000);
        using var rawValue = JsonDocument.Parse(JsonSerializer.Serialize(overlong));
        var action = async () => await service.SetRawPropertiesAsync(
            user.Id, deviceId,
            new Dictionary<string, JsonElement> { ["vendor.raw_mode"] = rawValue.RootElement.Clone() });

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task SetRawPropertiesAsync_rejects_keys_that_are_not_controllable()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetRawPropertiesAsync_rejects_keys_that_are_not_controllable));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 8, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var manager = Substitute.For<IPluginInstanceManager>();
        var plugin = new RecordingRawInputPlugin();
        var instanceId = Guid.NewGuid();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55bb",
            "Vendor Gadget",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow,
            pluginInstanceId: instanceId);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "vendor.raw_mode", "Raw Mode", true, null));
        await dbContext.SaveChangesAsync();

        using var rawValue = JsonDocument.Parse("\"x\"");
        var action = async () => await service.SetRawPropertiesAsync(
            user.Id,
            deviceId,
            new Dictionary<string, JsonElement> { ["vendor.not_a_capability"] = rawValue.RootElement.Clone() });

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedPayloads.Should().BeEmpty();
    }

    [Fact]
    public async Task SetRawPropertiesAsync_denies_when_user_cannot_control()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetRawPropertiesAsync_denies_when_user_cannot_control));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 8, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var manager = Substitute.For<IPluginInstanceManager>();
        var plugin = new RecordingRawInputPlugin();
        var instanceId = Guid.NewGuid();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55bb",
            "Vendor Gadget",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow,
            pluginInstanceId: instanceId);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "vendor.raw_mode", "Raw Mode", true, null));
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(user.Id, deviceId, DeviceAccessOverrideMode.ViewOnly, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        using var rawValue = JsonDocument.Parse("\"x\"");
        var action = async () => await service.SetRawPropertiesAsync(
            user.Id,
            deviceId,
            new Dictionary<string, JsonElement> { ["vendor.raw_mode"] = rawValue.RootElement.Clone() });

        await action.Should().ThrowAsync<DeviceAccessDeniedException>();
        plugin.ReceivedPayloads.Should().BeEmpty();
    }

    [Fact]
    public async Task GetTypedDeviceAsync_maps_capability_friendly_name_when_set()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDeviceAsync_maps_capability_friendly_name_when_set));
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
            "0x00124b0022aa55bb",
            "Switch",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);

        var cap1 = new DeviceCapability(Guid.NewGuid(), deviceId, "state_l1", "State", true, null);
        cap1.SetFriendlyName("Main Light");
        var cap2 = new DeviceCapability(Guid.NewGuid(), deviceId, "state_l2", "State", true, null);

        dbContext.DeviceCapabilities.AddRange(cap1, cap2);
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDeviceAsync(user.Id, deviceId);

        result.Capabilities.Should().HaveCount(2);
        result.Capabilities.Should().ContainSingle(c => c.CapabilityKey == "state_l1" && c.DisplayName == "Main Light" && c.FriendlyName == "Main Light");
        result.Capabilities.Should().ContainSingle(c => c.CapabilityKey == "state_l2" && c.DisplayName == "State" && c.FriendlyName == null);
    }

    [Fact]
    public async Task Typed_summary_and_detail_include_basic_tile_preferences_when_set()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Typed_summary_and_detail_include_basic_tile_preferences_when_set));
        var clock = new TestClock(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter,
            authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "ext", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow);
        device.SetBasicTilePreferences(new BasicTilePreferences("brightness", ["temperature"], Reeve.Domain.Entities.BasicTileVisibility.Shown), clock.UtcNow.AddSeconds(1));
        await dbContext.SaveChangesAsync();

        var summary = (await service.GetTypedDevicesAsync(user.Id)).Single(item => item.Id == deviceId);
        var detail = await service.GetTypedDeviceAsync(user.Id, deviceId);

        summary.BasicTilePreferences.Should().BeEquivalentTo(detail.BasicTilePreferences);
        detail.BasicTilePreferences.Should().BeEquivalentTo(new Reeve.Contracts.Devices.BasicTilePreferencesDto(
            "brightness", Reeve.Contracts.Devices.BasicTileStateLineDto.FromKeys(["temperature"]),
            Reeve.Contracts.Devices.BasicTileVisibility.Shown));
    }

    [Fact]
    public async Task Typed_summary_carries_the_newest_press_of_a_scene_controller_and_nothing_for_other_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Typed_summary_carries_the_newest_press_of_a_scene_controller_and_nothing_for_other_devices));
        var clock = new TestClock(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, new FakeDeviceRealtimeNotifier(), TestDomainMetrics.Create(), Substitute.For<IAuditWriter>(),
            authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var remoteId = Guid.NewGuid();
        var unpressedId = Guid.NewGuid();
        var lampId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, remoteId, "ext-remote", "Remote", "SceneController", null, DeviceAvailability.Online, clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, unpressedId, "ext-unpressed", "Unpressed", "SceneController", null, DeviceAvailability.Online, clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, lampId, "ext-lamp", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow);
        var newest = clock.UtcNow.AddMinutes(-5);
        dbContext.DeviceEventLogs.Add(new DeviceEventLog(Guid.NewGuid(), remoteId, clock.UtcNow.AddHours(-2), "button", 0, 1, null, null));
        dbContext.DeviceEventLogs.Add(new DeviceEventLog(Guid.NewGuid(), remoteId, newest, "button", 2, 1, null, null));
        dbContext.DeviceEventLogs.Add(new DeviceEventLog(Guid.NewGuid(), lampId, newest, "button", 1, 1, null, null));
        await dbContext.SaveChangesAsync();

        var summaries = await service.GetTypedDevicesAsync(user.Id);

        summaries.Single(item => item.Id == remoteId).LastEvent.Should().Be(new Reeve.Contracts.DeviceLastEventResponse(newest, 2));
        summaries.Single(item => item.Id == unpressedId).LastEvent.Should().BeNull();
        summaries.Single(item => item.Id == lampId).LastEvent.Should().BeNull();
    }

    [Fact]
    public async Task GetTypedDeviceAsync_projects_switch_channel_state_onto_canonical_surface()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDeviceAsync_projects_switch_channel_state_onto_canonical_surface));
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
            "0x00124b0022aa55bb",
            "Switch",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);

        var canonical = new Reeve.Contracts.Devices.Canonical.SwitchDevice(
            deviceId, device.SourceId, "Switch", true, clock.UtcNow,
            Channels: [new Reeve.Contracts.Devices.Canonical.SwitchChannel(0, IsOn: true)]);
        var typedStateDoc = JsonSerializer.SerializeToDocument(canonical, TypedStateSerializerOptions);
        var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(activeSourceId, null, clock.UtcNow, clock.UtcNow, typedStateJson: typedStateDoc));

        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDeviceAsync(user.Id, deviceId);

        result.Should().NotBeNull();
        result.DeviceType.Should().Be("Switch");
        result.CanonicalState.Should().NotBeNull();
        result.CanonicalState!.Should().NotContainKey("switch.channels[0].isOn");
    }

    [Fact]
    public async Task GetTypedDeviceAsync_applies_channel_label_override_to_descriptor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDeviceAsync_applies_channel_label_override_to_descriptor));
        var clock = new TestClock(new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        SeedChannelDescriptorDevice(dbContext, clock, deviceId, "0x00124b0022aa7701");
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "By the door"));
        await dbContext.SaveChangesAsync();

        var result = await service.GetTypedDeviceAsync(user.Id, deviceId);

        AssertChannelLabelOverridden(result.AvailabilityDescriptor);
    }

    [Fact]
    public async Task GetTypedDevicesAsync_applies_channel_label_override_to_descriptor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesAsync_applies_channel_label_override_to_descriptor));
        var clock = new TestClock(new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        SeedChannelDescriptorDevice(dbContext, clock, deviceId, "0x00124b0022aa7702");
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "By the door"));
        await dbContext.SaveChangesAsync();

        var results = await service.GetTypedDevicesAsync(user.Id);

        var result = results.Should().ContainSingle(r => r.Id == deviceId).Subject;
        AssertChannelLabelOverridden(result.AvailabilityDescriptor);
    }

    [Fact]
    public async Task GetTypedDevicesBulkAsync_applies_channel_label_override_to_descriptor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTypedDevicesBulkAsync_applies_channel_label_override_to_descriptor));
        var clock = new TestClock(new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var (_, manager) = CreatePluginInfra();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        SeedChannelDescriptorDevice(dbContext, clock, deviceId, "0x00124b0022aa7703");
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "By the door"));
        await dbContext.SaveChangesAsync();

        var results = await service.GetTypedDevicesBulkAsync(user.Id, new[] { deviceId });

        var result = results.Should().ContainSingle(r => r.Id == deviceId).Subject;
        AssertChannelLabelOverridden(result.AvailabilityDescriptor);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_dispatches_on_raw_index_when_gang_label_overridden()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_dispatches_on_raw_index_when_gang_label_overridden));
        var clock = new TestClock(new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero));
        var notifier = new FakeDeviceRealtimeNotifier();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var manager = Substitute.For<IPluginInstanceManager>();
        var plugin = new RecordingTypedInputPlugin();
        var instanceId = Guid.NewGuid();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");
        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), poolHostRefusals: FixedPoolHostRefusals.Never());
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0x00124b0022aa7704", "Test Outlet", "Outlet", null,
            DeviceAvailability.Online, clock.UtcNow, pluginInstanceId: instanceId);

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
                },
            });
        var canonical = new Reeve.Contracts.Devices.Canonical.OutletDevice(
            deviceId, device.SourceId, "Outlet", Online: true, LastUpdateUtc: clock.UtcNow,
            Channels: new[]
            {
                new Reeve.Contracts.Devices.Canonical.OutletChannel(0, IsOn: false, Label: "Left"),
                new Reeve.Contracts.Devices.Canonical.OutletChannel(1, IsOn: false, Label: "Right"),
            });
        var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        var typedStateDoc = JsonSerializer.SerializeToDocument(canonical, TypedStateSerializerOptions);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(activeSourceId, null, clock.UtcNow, clock.UtcNow, typedStateJson: typedStateDoc, capabilityDescriptorJson: descriptorDoc));
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "By the door"));
        await dbContext.SaveChangesAsync();

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Outlet,
            new[] { DeviceCommandValue.Toggle("outlet.channels[1].isOn", true) });

        await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle();
        var received = plugin.ReceivedCommands.Single().Command;
        received.Values.Should().ContainSingle();
        received.Values[0].Key.Should().Be("outlet.channels[1].isOn");
        received.Values[0].BoolValue.Should().Be(true);
    }

    private static void SeedChannelDescriptorDevice(ReeveDbContext dbContext, TestClock clock, Guid deviceId, string externalId)
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, externalId, "Test Outlet", "Outlet", null,
            DeviceAvailability.Online, clock.UtcNow);
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability(
                    "outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels",
                    ChannelLabels: null)
                {
                    Channels = [new ChannelDeclaration(1, "source-1", "State")],
                },
            });
        var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(activeSourceId, null, clock.UtcNow, clock.UtcNow, typedStateJson: null, capabilityDescriptorJson: descriptorDoc));
    }

    private static void AssertChannelLabelOverridden(CapabilityAvailabilityDescriptor? descriptor)
    {
        descriptor.Should().NotBeNull();
        var channelCap = descriptor!.Capabilities.Should().ContainSingle(c => c.Key == "outlet.channels").Subject;
        channelCap.Channels.Should().NotBeNull();
        var label = channelCap.Channels!.Should().ContainSingle(l => l.Number == 1).Subject;
        label.Label.Should().Be("By the door");
    }

    private static readonly JsonSerializerOptions TypedStateSerializerOptions =
        new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static User CreateHouseholdMember(ReeveDbContext dbContext, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        dbContext.SaveChanges();
        return user;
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

    private sealed class RecordingRawInputPlugin : IInputPlugin
    {
        public List<(string SourceId, string CommandName, string PayloadJson)> ReceivedPayloads { get; } = [];

        public bool SupportsTypedCommands => false;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        {
            ReceivedPayloads.Add((deviceSourceId, commandName, payloadJson));
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The raw command path must not route through the typed command overload.");

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingTypedInputPlugin : IInputPlugin
    {
        public List<(string SourceId, DeviceCommand Command)> ReceivedCommands { get; } = [];

        public bool SupportsTypedCommands => true;

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            ReceivedCommands.Add((deviceSourceId, command));
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The canonical command path must not route through the raw command overload.");

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
