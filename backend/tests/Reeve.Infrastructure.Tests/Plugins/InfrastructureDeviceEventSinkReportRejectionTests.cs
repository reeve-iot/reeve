using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkReportRejectionTests
{
    private const string SourceId = "0x00124b0022aa0001";
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly FakeAlerts alerts = new();
    private IOpenAlertReader? openAlerts;

    [Fact]
    public async Task A_discovered_device_with_a_duplicate_channel_number_raises_the_alert_once_and_a_following_valid_report_clears_it()
    {
        await using var sink = CreateSink();
        var duplicate = new DiscoveredSwitchDevice(SourceId, "Switch", null,
        [
            new DiscoveredSwitchChannel(0, "One", "state", true), new DiscoveredSwitchChannel(0, "Two", "state_l2", true),
        ]);

        await sink.DeviceDiscoveredAsync(duplicate, CancellationToken.None);
        await sink.DeviceDiscoveredAsync(duplicate, CancellationToken.None);

        alerts.Raised.Should().ContainSingle();
        alerts.Open.Should().ContainSingle().Which.Value.Parameters.Should()
            .Contain("pluginInstanceId", instanceId.ToString("D")).And.Contain("code", "device.report_rejected").And.Contain("subject", SourceId);

        await sink.DeviceDiscoveredAsync(new DiscoveredCoordinatorDevice(SourceId, "Switch", null), CancellationToken.None);

        alerts.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rejected_capability_descriptor_raises_the_alert_and_a_valid_one_clears_it()
    {
        await using var sink = CreateSink();

        await sink.DeviceCapabilitiesChangedAsync(SourceId, Descriptor(Channel("a", 0, "id-1"), Channel("b", 0, "id-2")), CancellationToken.None);

        alerts.Open.Should().ContainSingle();

        await sink.DeviceCapabilitiesChangedAsync(SourceId, Descriptor(Channel("a", 0, "id-1"), Channel("b", 1, "id-1")), CancellationToken.None);

        alerts.Open.Should().BeEmpty("one channel identity in two capabilities is accepted");
    }

    [Fact]
    public async Task An_accepted_report_for_a_source_that_was_never_rejected_writes_no_alert()
    {
        await using var sink = CreateSink();

        await sink.DeviceCapabilitiesChangedAsync(SourceId, Descriptor(Channel("a", 0, "id-1")), CancellationToken.None);
        await sink.DeviceDiscoveredAsync(new DiscoveredCoordinatorDevice(SourceId, "Hub", null), CancellationToken.None);

        alerts.Raised.Should().BeEmpty();
        alerts.Cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task The_plugin_removing_a_source_that_was_rejected_before_it_was_ever_stored_clears_the_alert()
    {
        await using var sink = CreateSink();
        await sink.DeviceCapabilitiesChangedAsync(SourceId, Descriptor(Channel("a", 0, "id-1"), Channel("b", 0, "id-2")), CancellationToken.None);
        alerts.Open.Should().ContainSingle();

        await sink.DeviceRemovedAsync(SourceId, CancellationToken.None);

        alerts.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task With_a_successful_store_read_an_accepted_report_clears_an_alert_an_earlier_process_raised()
    {
        var fingerprint = PluginIssueAlerts.FingerprintOf(instanceId, "device.report_rejected", SourceId);
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, Reeve.Domain.Entities.IssueSeverity.Warning, new AlertPayload("old", null, null, null, null), DateTimeOffset.UnixEpoch));
        var reader = Substitute.For<IOpenAlertReader>();
        reader.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new OpenAlertRef(fingerprint.Hash, "plugin.issue", fingerprint.Parameters, null)]);
        openAlerts = reader;
        await using var sink = CreateSink();

        await sink.DeviceCapabilitiesChangedAsync(SourceId, Descriptor(Channel("a", 0, "id-1")), CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync(SourceId, Descriptor(Channel("a", 0, "id-1")), CancellationToken.None);

        alerts.Open.Should().BeEmpty();
        await reader.Received(1).ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    private static CapabilityAvailabilityDescriptor Descriptor(params CapabilityAvailability[] capabilities) => new(Reeve.Contracts.Devices.Canonical.DeviceType.Switch, capabilities);

    private static CapabilityAvailability Channel(string key, int number, string id) => new(key, CapabilityKind.Channel, true, key)
    { Channels = [new ChannelDeclaration(number, id, key)] };

    private InfrastructureDeviceEventSink CreateSink()
    {
        var runtimeService = Substitute.For<IPluginDeviceRuntimeService>();
        runtimeService
            .SyncDiscoveredDeviceAsync(Arg.Any<PluginDeviceRuntimeDiscoveryRequest>(), Arg.Any<IReadOnlyCollection<DeviceCapabilityDto>>(),
                Arg.Any<SourceHealth>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>())
            .Returns((PluginDeviceRuntimeResolution)null!);
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IPluginDeviceRuntimeService)).Returns(runtimeService);
        serviceProvider.GetService(typeof(ISystemClock)).Returns(clock);
        serviceProvider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        serviceProvider.GetService(typeof(Reeve.Application.Devices.ModelChanges.IDeviceModelGate))
            .Returns(Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>());
        serviceProvider.GetService(typeof(IDeviceRealtimeNotifier)).Returns(Substitute.For<IDeviceRealtimeNotifier>());
        serviceProvider.GetService(typeof(IAlertRegistry)).Returns(alerts);
        serviceProvider.GetService(typeof(IAlertLookup)).Returns(alerts);
        serviceProvider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
        if (openAlerts is not null) serviceProvider.GetService(typeof(IOpenAlertReader)).Returns(openAlerts);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Timeout=1").Options));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        return new InfrastructureDeviceEventSink(
            instanceId,
            scopeFactory,
            IngestViewCaching.Standalone(clock),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private sealed class FakeAlerts : IAlertRegistry, IAlertLookup
    {
        public Dictionary<string, AlertRecord> Open { get; } = [];
        public List<string> Raised { get; } = [];
        public List<string> Cleared { get; } = [];

        public Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
        {
            Raised.Add(request.Fingerprint.Hash);
            Open[request.Fingerprint.Hash] = new AlertRecord(Guid.NewGuid(), request.Fingerprint.Hash, request.Fingerprint.Kind,
                request.Fingerprint.Parameters, request.Fingerprint.PluginInstanceId, request.Severity, AlertLifecycle.Condition,
                request.Payload, true, AlertState.Open, 1, 1, request.RaisedAtUtc, request.RaisedAtUtc, null, 0, request.RaisedAtUtc,
                null, null, null, null);
            return Task.CompletedTask;
        }

        public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, CancellationToken cancellationToken = default,
            DateTimeOffset? unlessSeenAfter = null)
        {
            Cleared.Add(fingerprint);
            return Task.FromResult(Open.Remove(fingerprint));
        }

        public Task<AlertRecord?> FindAsync(string fingerprint, CancellationToken cancellationToken = default)
            => Task.FromResult(Open.GetValueOrDefault(fingerprint));

        public Task<AlertRecord?> FindAsync(Guid alertId, CancellationToken cancellationToken = default)
            => Task.FromResult(Open.Values.FirstOrDefault(record => record.Id == alertId));

        public Task<bool> ClearRollAsync(string fingerprint, Guid intentId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
