using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class ChannelDescriptorStartupCheckTests
{
    [Fact]
    public async Task Startup_check_reports_channel_capability_without_declarations()
    {
        using var db = TestDbContextFactory.Create(nameof(Startup_check_reports_channel_capability_without_declarations));
        var now = DateTimeOffset.Parse("2026-10-06T10:00:00Z");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "outlet-empty", "Outlet", "Outlet", null,
            DeviceAvailability.Online, now);
        var state = new OutletDevice(device.Id, "outlet-empty", "Outlet", true, now,
            Channels: [new OutletChannel(8, true)]);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(device.Sources.Single().Id, null, now, now,
            JsonSerializer.SerializeToDocument(state, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        var logger = new CapturingLogger();

        await ChannelDescriptorStartupCheck.RunAsync(db, logger, CancellationToken.None);

        logger.Entries.Any(entry => entry.Properties.TryGetValue("StateChannelCount", out var count) && Equals(count, 1)).Should().BeTrue();
        logger.Entries.Any(entry => entry.Properties.TryGetValue("ChannelNumber", out var number) && Equals(number, 8)).Should().BeTrue();
        logger.Entries.Should().NotBeEmpty().And.OnlyContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Startup_check_reports_declared_channels_when_typed_state_has_not_arrived()
    {
        using var db = TestDbContextFactory.Create(nameof(Startup_check_reports_declared_channels_when_typed_state_has_not_arrived));
        var now = DateTimeOffset.Parse("2026-10-06T10:00:00Z");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "outlet-awaiting-state", "Outlet", "Outlet", null,
            DeviceAvailability.Online, now);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(3, "plug-3", "Outlet 3")],
        }]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(device.Sources.Single().Id, null, now, now,
            typedStateJson: null,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        var logger = new CapturingLogger();

        await ChannelDescriptorStartupCheck.RunAsync(db, logger, CancellationToken.None);

        logger.Entries.Should().ContainSingle(entry =>
            Equals(entry.Properties.GetValueOrDefault("ChannelNumber"), 3));
    }

    [Fact]
    public async Task Startup_check_logs_state_only_numbers_without_rewriting_descriptor_or_state()
    {
        using var db = TestDbContextFactory.Create(nameof(Startup_check_logs_state_only_numbers_without_rewriting_descriptor_or_state));
        var now = DateTimeOffset.Parse("2026-10-06T10:00:00Z");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "outlet", "Outlet", "Outlet", null,
            DeviceAvailability.Online, now);
        var canonical = new OutletDevice(device.Id, "outlet", "Outlet", true, now,
            Channels: [new OutletChannel(8, true), new OutletChannel(9, false)]);
        var stateJson = JsonSerializer.SerializeToDocument(canonical, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(8, "plug-8", "Outlet 8")],
        }]);
        var descriptorJson = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        var sourceId = device.Sources.Single().Id;
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, now, now, stateJson, descriptorJson));
        await db.SaveChangesAsync();
        var logger = new CapturingLogger();

        await ChannelDescriptorStartupCheck.RunAsync(db, logger, CancellationToken.None);
        await ChannelDescriptorStartupCheck.RunAsync(db, logger, CancellationToken.None);

        logger.Entries.Count(entry => entry.Properties.TryGetValue("ChannelNumber", out var number) && Equals(number, 9)).Should().Be(2);
        logger.Entries.Where(entry => entry.Properties.TryGetValue("ChannelNumber", out var number) && Equals(number, 9))
            .Should().NotBeEmpty().And.OnlyContain(entry => entry.Level == LogLevel.Warning);
        var persisted = await db.DeviceCurrentStates.FindAsync(sourceId);
        persisted!.CapabilityDescriptorJson!.RootElement.GetProperty("capabilities")[0]
            .GetProperty("channels")[0].GetProperty("number").GetInt32().Should().Be(8);
        persisted.TypedStateJson!.RootElement.GetProperty("channels").GetArrayLength().Should().Be(2);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new LogEntry(logLevel, properties));
        }
    }

    private sealed record LogEntry(LogLevel Level, IReadOnlyDictionary<string, object?> Properties);
}
