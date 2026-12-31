using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Helpers;
using Reeve.Tests.Shared;
using CanonicalDevice = Reeve.Contracts.Devices.Canonical.CanonicalDevice;
using LightDevice = Reeve.Contracts.Devices.Canonical.LightDevice;
using SmokeCoDetectorDevice = Reeve.Contracts.Devices.Canonical.SmokeCoDetectorDevice;
using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class ActiveSourceSwitchesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Automations_get_the_new_source_although_the_clients_cannot_be_told(bool sessionLossReadable)
    {
        var database = Guid.NewGuid().ToString();
        var values = Substitute.For<IDeviceRealtimeNotifier>();
        values.NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the hub is gone"));
        var switched = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        switched.NotifyActiveSourceChangedAsync(Arg.Any<LogicalDeviceActiveSourceChangedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the hub is gone"));

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton(values);
        services.AddSingleton(switched);
        if (sessionLossReadable)
        {
            services.AddScoped(_ => TestSessionLoss.None());
        }

        await using var provider = services.BuildServiceProvider();
        var (deviceId, backupSourceId) = await SwitchedToBackupAsync(provider);

        var graph = new HelperGraphTestState();
        var helperId = Guid.NewGuid();
        graph.Name(deviceId, "Lamp");
        graph.SetDependencies(helperId, ["deviceRaw:Lamp"]);
        var requests = new RecordingHelperRequests();
        var typedFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var fed = new ConcurrentQueue<Guid>();
        typedFeed.SubscribeCanonical((_, _, stamp, _) =>
        {
            fed.Enqueue(stamp.SourceId);
            return Task.CompletedTask;
        });
        var switches = new ActiveSourceSwitches(
            provider.GetRequiredService<IServiceScopeFactory>(), new FakeLiveDeviceStates(), typedFeed,
            new RecordingDefinitionAnnouncer(), graph.Graphs, requests, TestHelperMetrics.Create(), new TestClock(Now),
            Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
            NullLogger<ActiveSourceSwitches>.Instance);

        await switches.AnnounceAsync([deviceId]);

        fed.Should().Equal(backupSourceId);
        requests.RequestedAfterSwitch.Should().Equal(helperId);
    }

    [Fact]
    public async Task A_report_taken_while_the_definitions_are_sent_keeps_the_older_values_from_the_clients()
    {
        var database = Guid.NewGuid().ToString();
        var values = Substitute.For<IDeviceRealtimeNotifier>();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton(values);
        services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
        services.AddScoped(_ => TestSessionLoss.None());
        await using var provider = services.BuildServiceProvider();
        var reporting = await SwitchedToBackupAsync(provider);
        var quiet = await SwitchedToBackupAsync(provider);
        var live = new FakeLiveDeviceStates();
        live.Hold(reporting.DeviceId, new HeldSourceState(reporting.BackupSourceId, "{}", null, Now, Now, 5));
        var definitions = Substitute.For<IDeviceDefinitionAnnouncer>();
        definitions.AnnounceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => live.ReportAsync(
                reporting.DeviceId,
                [new DeviceReport(reporting.BackupSourceId, "{}", null, Now, Now, [])],
                CancellationToken.None));
        var switches = new ActiveSourceSwitches(
            provider.GetRequiredService<IServiceScopeFactory>(), live,
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), definitions,
            new HelperGraphTestState().Graphs, new RecordingHelperRequests(), TestHelperMetrics.Create(), new TestClock(Now),
            Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
            NullLogger<ActiveSourceSwitches>.Instance);

        await switches.AnnounceAsync([reporting.DeviceId, quiet.DeviceId]);

        await values.Received(1).NotifyDeviceStateChangedAsync(
            Arg.Is<DeviceStateChangedEvent>(sent => sent.DeviceId == quiet.DeviceId), Arg.Any<CancellationToken>());
        await values.DidNotReceive().NotifyDeviceStateChangedAsync(
            Arg.Is<DeviceStateChangedEvent>(sent => sent.DeviceId == reporting.DeviceId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_switch_announced_without_state_tells_the_clients_the_definition_and_the_source_but_no_values()
    {
        var database = Guid.NewGuid().ToString();
        var values = Substitute.For<IDeviceRealtimeNotifier>();
        var switched = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton(values);
        services.AddSingleton(switched);
        services.AddScoped(_ => TestSessionLoss.None());
        await using var provider = services.BuildServiceProvider();
        var (deviceId, backupSourceId) = await SwitchedToBackupAsync(provider);
        var definitions = new RecordingDefinitionAnnouncer();
        var switches = new ActiveSourceSwitches(
            provider.GetRequiredService<IServiceScopeFactory>(), new FakeLiveDeviceStates(),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), definitions,
            new HelperGraphTestState().Graphs, new RecordingHelperRequests(), TestHelperMetrics.Create(), new TestClock(Now),
            Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
            NullLogger<ActiveSourceSwitches>.Instance);

        await switches.AnnounceWithoutStateAsync(deviceId);

        definitions.Announced.Should().Equal(deviceId);
        await switched.Received(1).NotifyActiveSourceChangedAsync(
            new LogicalDeviceActiveSourceChangedEvent(deviceId, backupSourceId), Arg.Any<CancellationToken>());
        await values.DidNotReceive().NotifyDeviceStateChangedAsync(
            Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(3600, true)]
    public async Task A_switch_to_a_quiet_source_calls_a_smoke_detector_silent_only_with_its_own_window(
        int? windowSeconds,
        bool silent)
    {
        var database = Guid.NewGuid().ToString();
        var values = Substitute.For<IDeviceRealtimeNotifier>();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton(values);
        services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
        services.AddScoped(_ => TestSessionLoss.None());
        await using var provider = services.BuildServiceProvider();
        var (deviceId, _) = await SwitchedToBackupAsync(provider, "SmokeCoDetector", windowSeconds);
        var switches = new ActiveSourceSwitches(
            provider.GetRequiredService<IServiceScopeFactory>(), new FakeLiveDeviceStates(),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new RecordingDefinitionAnnouncer(), new HelperGraphTestState().Graphs, new RecordingHelperRequests(),
            TestHelperMetrics.Create(), new TestClock(Now.AddHours(25)),
            Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
            NullLogger<ActiveSourceSwitches>.Instance);

        await switches.AnnounceAsync([deviceId]);

        await values.Received(1).NotifyDeviceStateChangedAsync(
            Arg.Is<DeviceStateChangedEvent>(sent => sent.DeviceId == deviceId && sent.Silent == silent),
            Arg.Any<CancellationToken>());
    }

    private static async Task<(Guid DeviceId, Guid BackupSourceId)> SwitchedToBackupAsync(
        IServiceProvider provider,
        string deviceType = "Light",
        int? windowSeconds = null)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instanceId = Guid.NewGuid();
        var main = new DeviceSource(instanceId, "lamp-main", deviceType, null, Now);
        var backup = new DeviceSource(instanceId, "lamp-backup", deviceType, null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), deviceType, "Lamp", null, main, Now);
        device.SetFreshnessTtlSecondsOverride(windowSeconds, Now);
        device.AttachSource(backup, Now);
        device.RecordSourceHealth(main.Id, SourceHealth.Online, Now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Online, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.AddRange(StateOf(main), StateOf(backup));
        await db.SaveChangesAsync();
        device.RecordSourceHealth(main.Id, SourceHealth.Offline, Now);
        await db.SaveChangesAsync();
        device.ActiveSourceId.Should().Be(backup.Id);
        return (device.Id, backup.Id);
    }

    private static DeviceCurrentState StateOf(DeviceSource source)
    {
        CanonicalDevice state = source.DeviceType == "Light"
            ? new LightDevice(Guid.NewGuid(), source.ExternalId, "Lamp", Online: true, Now, IsOn: true, Brightness: 50)
            : new SmokeCoDetectorDevice(Guid.NewGuid(), source.ExternalId, "Lamp", Online: true, Now, SmokeDetected: false);
        return new DeviceCurrentState(
            source.Id, JsonDocument.Parse("{}"), Now, Now,
            JsonSerializer.SerializeToDocument(state, state.GetType(), JsonSerializerOptions.Web));
    }
}
