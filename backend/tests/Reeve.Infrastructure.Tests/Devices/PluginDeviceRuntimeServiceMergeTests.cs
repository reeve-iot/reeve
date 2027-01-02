using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;
using DomainMergeMatchKind = Reeve.Domain.Entities.MergeMatchKind;
using ContractDeviceCapabilityDto = Reeve.Contracts.Devices.DeviceCapabilityDto;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class PluginDeviceRuntimeServiceMergeTests
{
    private static ReeveDbContext CreateDbContext(string dbName) =>
        new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(dbName)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options);

    private static PluginDeviceRuntimeService CreateService(ReeveDbContext db, DateTimeOffset now,
        Microsoft.Extensions.Logging.ILogger<PluginDeviceRuntimeService>? logger = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        return new PluginDeviceRuntimeService(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, new NoOpDeviceRealtimeNotifier(), logger ?? NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(clock), new SettableConfigView<Reeve.Application.Alerts.OpenAlertState>());
    }

    private static PluginDeviceRuntimeDiscoveryRequest BuildRequest(Guid instanceId, string externalId, string friendlyName) =>
        new PluginDeviceRuntimeDiscoveryRequest(
            PluginInstanceId: instanceId,
            ExternalId: externalId,
            SourceUniqueKey: externalId,
            DeviceType: "Light",
            FriendlyName: friendlyName,
            FirmwareVersion: null);

    private static readonly IReadOnlyCollection<ContractDeviceCapabilityDto> EmptyCapabilities = Array.Empty<ContractDeviceCapabilityDto>();

    [Fact]
    public async Task SyncDiscoveredDevice_generates_name_merge_suggestion_for_existing_device_with_same_normalised_name()
    {
        var dbName = nameof(SyncDiscoveredDevice_generates_name_merge_suggestion_for_existing_device_with_same_normalised_name);
        var now = new DateTimeOffset(2026, 5, 30, 12, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test-plugin", "Test Plugin", true, now));

        var existingSource = new DeviceSource(instanceId, "ext-existing", "Light", null, now);
        var existingDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Living Room Lamp", null, existingSource, now);
        db.LogicalDevices.Add(existingDevice);
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        var req = BuildRequest(instanceId, "ext-new-001", "Living-Room-Lamp");
        await svc.SyncDiscoveredDeviceAsync(req, EmptyCapabilities, ContractSourceHealth.Online);

        var suggestions = await db.MergeSuggestions.ToListAsync();
        suggestions.Should().ContainSingle(
            "a new device with the same normalised name as an existing device must generate a merge suggestion");
        suggestions[0].MatchKind.Should().Be(DomainMergeMatchKind.Name);
        suggestions[0].Dismissed.Should().BeFalse();
    }

    [Fact]
    public async Task SyncDiscoveredDevice_does_not_generate_suggestion_for_distinct_names()
    {
        var dbName = nameof(SyncDiscoveredDevice_does_not_generate_suggestion_for_distinct_names);
        var now = new DateTimeOffset(2026, 5, 30, 12, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test-plugin", "Test Plugin", true, now));

        var existingSource = new DeviceSource(instanceId, "ext-kitchen", "Light", null, now);
        var existingDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Kitchen Light", null, existingSource, now);
        db.LogicalDevices.Add(existingDevice);
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        var req = BuildRequest(instanceId, "ext-bedroom-001", "Bedroom Light");
        await svc.SyncDiscoveredDeviceAsync(req, EmptyCapabilities, ContractSourceHealth.Online);

        var suggestions = await db.MergeSuggestions.ToListAsync();
        suggestions.Should().BeEmpty("devices with different names must NOT generate a merge suggestion");
    }

    [Fact]
    public async Task SyncDiscoveredDevice_does_not_duplicate_suggestion_for_repeated_discovery()
    {
        var dbName = nameof(SyncDiscoveredDevice_does_not_duplicate_suggestion_for_repeated_discovery);
        var now = new DateTimeOffset(2026, 5, 30, 12, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test-plugin", "Test Plugin", true, now));

        var existingSource = new DeviceSource(instanceId, "ext-a", "Light", null, now);
        var existingDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Garden Light", null, existingSource, now);
        db.LogicalDevices.Add(existingDevice);
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        var req = BuildRequest(instanceId, "ext-b", "Garden Light");
        await svc.SyncDiscoveredDeviceAsync(req, EmptyCapabilities, ContractSourceHealth.Online);

        await svc.SyncDiscoveredDeviceAsync(req, EmptyCapabilities, ContractSourceHealth.Online);

        var suggestions = await db.MergeSuggestions.ToListAsync();
        suggestions.Should().ContainSingle("repeated discovery of the same device must not create duplicate suggestions");
    }

    [Fact]
    public async Task MergeSuggestion_matches_across_providers_by_shared_mac_even_when_names_differ()
    {
        var dbName = nameof(MergeSuggestion_matches_across_providers_by_shared_mac_even_when_names_differ);
        var now = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test-plugin", "Test Plugin", true, now));

        var existingSource = new DeviceSource(instanceId, "A4:C1:38:5E:E5:81", "Sensor", null, now);
        var existingDevice = new LogicalDevice(Guid.NewGuid(), "Sensor", "LYWSD03MMC", null, existingSource, now);
        db.LogicalDevices.Add(existingDevice);
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        var req = BuildRequest(instanceId, "192.0.2.70/ble/a4:c1:38:5e:e5:81", "Bedroom Proxy Sensor");
        await svc.SyncDiscoveredDeviceAsync(req, EmptyCapabilities, ContractSourceHealth.Online);

        var suggestions = await db.MergeSuggestions.ToListAsync();
        suggestions.Should().ContainSingle("two feeds sharing a MAC are the same physical device and must be suggested for merge");
        suggestions[0].MatchKind.Should().Be(DomainMergeMatchKind.Mac);
        suggestions[0].MatchValue.Should().Be("a4:c1:38:5e:e5:81");
    }

    [Fact]
    public async Task MergeSuggestion_not_created_for_same_model_name_when_macs_differ()
    {
        var dbName = nameof(MergeSuggestion_not_created_for_same_model_name_when_macs_differ);
        var now = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test-plugin", "Test Plugin", true, now));

        var existingSource = new DeviceSource(instanceId, "A4:C1:38:2D:5D:2E", "Sensor", null, now);
        var existingDevice = new LogicalDevice(Guid.NewGuid(), "Sensor", "LYWSD03MMC", null, existingSource, now);
        db.LogicalDevices.Add(existingDevice);
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        var req = BuildRequest(instanceId, "A4:C1:38:5E:E5:81", "LYWSD03MMC");
        await svc.SyncDiscoveredDeviceAsync(req, EmptyCapabilities, ContractSourceHealth.Online);

        var suggestions = await db.MergeSuggestions.ToListAsync();
        suggestions.Should().BeEmpty(
            "two hardware-addressable devices whose MACs differ are DIFFERENT devices and must never be merged on a model-name collision");
    }

    [Fact]
    public async Task MergeSuggestion_falls_back_to_name_when_one_side_has_no_hardware_address()
    {
        var dbName = nameof(MergeSuggestion_falls_back_to_name_when_one_side_has_no_hardware_address);
        var now = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test-plugin", "Test Plugin", true, now));

        var existingSource = new DeviceSource(instanceId, "A4:C1:38:5E:E5:81", "Light", null, now);
        var existingDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Hallway Light", null, existingSource, now);
        db.LogicalDevices.Add(existingDevice);
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        var req = BuildRequest(instanceId, "cloud:hallway-light", "Hallway Light");
        await svc.SyncDiscoveredDeviceAsync(req, EmptyCapabilities, ContractSourceHealth.Online);

        var suggestions = await db.MergeSuggestions.ToListAsync();
        suggestions.Should().ContainSingle("when one side exposes no hardware address the name heuristic must still surface a suggestion");
        suggestions[0].MatchKind.Should().Be(DomainMergeMatchKind.Name);
    }

    private static PluginDeviceRuntimeDiscoveryRequest BuildTypedRequest(Guid instanceId, string externalId, string deviceType) =>
        new PluginDeviceRuntimeDiscoveryRequest(
            PluginInstanceId: instanceId,
            ExternalId: externalId,
            SourceUniqueKey: externalId,
            DeviceType: deviceType,
            FriendlyName: "Eve Thermo",
            FirmwareVersion: null);

    [Fact]
    public async Task Rediscovery_without_a_descriptor_keeps_unknown_single_source_device_type()
    {
        var dbName = nameof(Rediscovery_without_a_descriptor_keeps_unknown_single_source_device_type);
        var now = new DateTimeOffset(2026, 7, 3, 0, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "matter", "Matter", true, now));
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        await svc.SyncDiscoveredDeviceAsync(BuildTypedRequest(instanceId, "422:1", "Unknown"), EmptyCapabilities, ContractSourceHealth.Online);

        await svc.SyncDiscoveredDeviceAsync(BuildTypedRequest(instanceId, "422:1", "Climate"), EmptyCapabilities, ContractSourceHealth.Online);

        var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync();
        device.DeviceType.Should().Be("Unknown");
        device.Sources.Single().DeviceType.Should().Be("Unknown");
    }

    [Fact]
    public async Task Rediscovery_with_new_type_leaves_concrete_single_source_device_to_the_model_gate()
    {
        var dbName = nameof(Rediscovery_with_new_type_leaves_concrete_single_source_device_to_the_model_gate);
        var now = new DateTimeOffset(2026, 7, 3, 0, 0, 0, TimeSpan.Zero);

        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "matter", "Matter", true, now));
        await db.SaveChangesAsync();

        var svc = CreateService(db, now);

        await svc.SyncDiscoveredDeviceAsync(BuildTypedRequest(instanceId, "422:1", "Sensor"), EmptyCapabilities, ContractSourceHealth.Online);
        await svc.SyncDiscoveredDeviceAsync(BuildTypedRequest(instanceId, "422:1", "Climate"), EmptyCapabilities, ContractSourceHealth.Online);

        var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync();
        device.DeviceType.Should().Be("Sensor");
        device.Sources.Single().DeviceType.Should().Be("Sensor");
    }

    [Fact]
    public async Task Rediscovery_without_a_descriptor_warns_that_the_concrete_type_stays()
    {
        var dbName = nameof(Rediscovery_without_a_descriptor_warns_that_the_concrete_type_stays);
        var now = new DateTimeOffset(2026, 7, 3, 0, 0, 0, TimeSpan.Zero);
        using var db = CreateDbContext(dbName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "matter", "Matter", true, now));
        await db.SaveChangesAsync();
        var logger = new CapturingLogger();
        var svc = CreateService(db, now, logger);
        await svc.SyncDiscoveredDeviceAsync(BuildTypedRequest(instanceId, "422:1", "Sensor"), EmptyCapabilities, ContractSourceHealth.Online);

        await svc.SyncDiscoveredDeviceAsync(BuildTypedRequest(instanceId, "422:1", "Climate"), EmptyCapabilities, ContractSourceHealth.Online);
        logger.Levels.Should().Contain(Microsoft.Extensions.Logging.LogLevel.Warning);

        logger.Levels.Clear();
        await svc.SyncDiscoveredDeviceAsync(BuildTypedRequest(instanceId, "422:1", "Climate") with { DescriptorFollows = true },
            EmptyCapabilities, ContractSourceHealth.Online);
        logger.Levels.Should().NotContain(Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<PluginDeviceRuntimeService>
    {
        public List<Microsoft.Extensions.Logging.LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }
}
