using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveSinkPublishTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task An_availability_change_publishes_the_state_and_version_only_the_grain_holds()
    {
        var device = await world.SeedAsync(
            TestLamps.Light(brightness: 10), TestLamps.Descriptor(), health: SourceHealth.Offline);
        var version = await world.ReportAsync(device, TestLamps.Light(brightness: 70));
        var published = new List<(double? Brightness, InfrastructureTypedDeviceStateFeed.CanonicalStateStamp Stamp)>();
        var feed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        feed.SubscribeCanonical((_, state, stamp, _) =>
        {
            lock (published) { published.Add((state["light.brightness"]?.Number, stamp)); }
            return Task.CompletedTask;
        });
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier);

        await using (var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier, typedFeed: feed))
        {
            await sink.DeviceAvailabilityChangedAsync(device.ExternalId, true, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        published.Should().ContainSingle().Which.Should().Be(
            ((double?)70, new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(device.SourceId, version)));
    }

    [Fact]
    public async Task A_descriptor_publish_pushes_the_state_only_the_grain_holds()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), """{"level":10}""");
        await world.ReportAsync(device, TestLamps.Light(brightness: 70), """{"level":70}""");
        var pushed = new List<DeviceStateChangedEvent>();
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var provider = Services(notifier);
        var narrowed = new CapabilityAvailabilityDescriptor(
            DeviceType.Light, [.. TestLamps.Descriptor().Capabilities.Take(2)]);

        await using (var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync(device.ExternalId, narrowed, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        var push = pushed.Should().ContainSingle(e => e.DeviceId == device.DeviceId).Subject;
        push.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
        push.State!.Value.GetProperty("level").GetInt32().Should().Be(70);
    }

    [Fact]
    public async Task A_repeated_report_of_a_warm_device_sends_no_statement()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier);
        await using var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier);
        async Task ReportAsync()
        {
            await sink.DeviceStateChangedAsync(
                device.ExternalId, TestLamps.Light(brightness: 70), rawVendorPayload: null, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        var beforeTheFirstReport = world.SiloCommands.Count;
        await ReportAsync();
        await ReportAsync();
        var sinkStatements = world.Commands.Count;
        var siloStatements = world.SiloCommands.Count;

        await ReportAsync();

        siloStatements.Should().BeGreaterThan(beforeTheFirstReport, "the grain learns its sources through the counted context");
        world.Commands.Count.Should().Be(sinkStatements);
        world.SiloCommands.Count.Should().Be(siloStatements);
    }

    [Fact]
    public async Task A_device_whose_grain_does_not_answer_is_stored_once_it_answers_and_the_rest_of_its_batch_at_once()
    {
        var silent = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var other = await world.SeedAsync(
            TestLamps.Light(brightness: 10), TestLamps.Descriptor(), pluginInstanceId: silent.PluginInstanceId);
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(_ => throw new InvalidOperationException("no grain answers"));
        var states = new OneSilentDevice(world.States, new GrainDeviceStates(cluster, world.Writer), silent.DeviceId);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier, states);
        var sinkTime = new WatchedTime();
        await using var sink = new InfrastructureDeviceEventSink(
            silent.PluginInstanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            world.Clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>(),
            timeProvider: sinkTime);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.BeforeProcessBatchAsync = async cancellationToken =>
        {
            sink.BeforeProcessBatchAsync = null;
            entered.SetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        Task ReportAsync(string externalId) => sink.DeviceStateChangedAsync(
            externalId, TestLamps.Light(brightness: 70), rawVendorPayload: null, CancellationToken.None);

        await ReportAsync("prime");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await ReportAsync(silent.ExternalId);
        await ReportAsync(other.ExternalId);
        release.SetResult();
        await Spin.UntilAsync(() => sinkTime.Armed, TimeSpan.FromSeconds(30), "the pass with the silent grain ended");
        await world.Writer.FlushAsync(CancellationToken.None);

        (await BrightnessOfRowAsync(other)).Should().Be(70);
        (await BrightnessOfRowAsync(silent)).Should().Be(10);

        states.Silent = false;
        sinkTime.Advance(DeviceIngestQueue.FailedPassRetryDelay);
        await sink.WaitForSinkFlushAsync();
        await world.Writer.FlushAsync(CancellationToken.None);

        (await BrightnessOfRowAsync(silent)).Should().Be(70);
    }

    private async Task<double> BrightnessOfRowAsync(SeededDevice device)
    {
        using var typed = JsonDocument.Parse((await world.RowAsync(device.SourceId))!.TypedJson!);
        return typed.RootElement.GetProperty("brightness").GetDouble();
    }

    private sealed class OneSilentDevice(ILiveDeviceStates answering, ILiveDeviceStates unanswering, Guid silentDeviceId)
        : ILiveDeviceStates
    {
        private volatile bool silent = true;

        public bool Silent
        {
            set => silent = value;
        }

        public Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
            IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken) =>
            answering.ReadAsync(devices, cancellationToken);

        public Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
            Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken) =>
            (silent && logicalDeviceId == silentDeviceId ? unanswering : answering)
                .ReportAsync(logicalDeviceId, reports, cancellationToken);

        public UnwrittenDeviceStates Unwritten() => answering.Unwritten();

        public Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command) =>
            answering.AcceptedAsync(logicalDeviceId, command);

        public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds) => answering.ResetAsync(logicalDeviceIds);
    }

    private ServiceProvider Services(IDeviceRealtimeNotifier notifier, ILiveDeviceStates? states = null) =>
        world.InvalidatingServices(services =>
        {
            if (states is not null)
            {
                services.AddSingleton(states);
            }

            services.AddSingleton(notifier);
            services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton(Substitute.For<IHelperDeviceRenameHandler>());
            services.AddSingleton<TelemetryLastValues>();
        });
}
