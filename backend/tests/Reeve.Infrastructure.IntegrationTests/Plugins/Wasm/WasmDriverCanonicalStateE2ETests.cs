using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmDriverCanonicalStateE2ETests
{
    private const string ChannelKey = "switch.channels[1].isOn";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "mqtt-device-driver.wasm"));

    public WasmDriverCanonicalStateE2ETests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    [Fact]
    public async Task A_wasm_driven_switch_gets_canonical_state_and_fires_a_state_change_trigger()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 11, 5, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = InfrastructureDeviceEventSinkCanonicalStateTests.CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        await db.SaveChangesAsync();
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        await using var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(provider, instanceId, clock, notifier, deviceStateFeed: feed);
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var module = runtime.LoadModule(FixturePath, new WasmModuleOptions { HostServices = host });

        async Task PublishAsync(string payload)
        {
            (await runtime.CallAsync(module, "on_event",
                $"{{\"type\":\"mqtt\",\"topic\":\"home/switch1\",\"payload\":\"{payload}\"}}", CancellationToken.None)).Should().Be("{}");
            await sink.WaitForSinkFlushAsync();
        }

        await PublishAsync("ON");
        var deviceId = (await ReadSwitchAsync(db)).Id;
        (await ReadChannelAsync(db)).Should().Be("true", "the guest's canonical record is the device's canonical state");

        var observed = new ObservedFeed(feed);
        var fires = 0;
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trigger = new StateChangeTriggerPlugin(observed, new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = ChannelKey,
            ["toValue"] = "true",
        }, provider.GetRequiredService<IServiceScopeFactory>());
        await trigger.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) =>
        {
            Interlocked.Increment(ref fires);
            fired.TrySetResult();
            return Task.CompletedTask;
        }), CancellationToken.None);

        await PublishAsync("OFF");
        (await observed.Handled.WaitAsync(Bound)).Should().BeTrue("the trigger handles the OFF snapshot");
        (await ReadChannelAsync(db)).Should().Be("false");
        fires.Should().Be(0);

        await PublishAsync("ON");
        await fired.Task.WaitAsync(Bound);

        fires.Should().Be(1, "the channel's canonical value went false to true once");
        await trigger.DisposeAsync();
    }

    private static async Task<Reeve.Domain.Entities.LogicalDevice> ReadSwitchAsync(ReeveDbContext db)
    {
        db.ChangeTracker.Clear();
        var devices = await db.LogicalDevices.AsNoTracking()
            .Include(d => d.Sources).ThenInclude(s => s.CurrentState)
            .ToListAsync();
        return devices.Should().ContainSingle(d => d.SourceId == "mqtt-switch-1").Subject;
    }

    private static async Task<string?> ReadChannelAsync(ReeveDbContext db)
    {
        var state = CanonicalDeviceStateReader.Read(await ReadSwitchAsync(db));
        state.Should().NotBeNull("a WASM-driven typed switch has canonical state");
        return state!.TryGetValue(ChannelKey, out var value) ? value.ToCanonicalString() : null;
    }

    private sealed class ObservedFeed(IDeviceStateFeed inner) : IDeviceStateFeed
    {
        private Func<DeviceStateSnapshot, CancellationToken, Task>? _wrapped;

        public SemaphoreSlim Handled { get; } = new(0);

        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            _wrapped = async (snapshot, cancellationToken) =>
            {
                await handler(snapshot, cancellationToken);
                Handled.Release();
            };
            inner.Subscribe(_wrapped);
        }

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            if (_wrapped is not null) inner.Unsubscribe(_wrapped);
        }
    }
}
