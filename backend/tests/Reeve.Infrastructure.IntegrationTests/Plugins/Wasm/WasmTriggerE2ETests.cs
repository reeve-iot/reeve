using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmTriggerE2ETests
{
    private static WasmPluginDescriptor TriggerDescriptor() =>
        WasmDescriptorJson.Parse("{\"schemaVersion\":\"1.0.0\",\"kind\":\"trigger\",\"displayName\":\"T\"}");

    private static IServiceScopeFactory BuildScopeFactory(ITypedDeviceStateFeed grantedFeed)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();

        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(HostWithDeviceRead(grantedFeed)));
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));

        sc.AddSingleton(hostFactory);
        sc.AddSingleton(resolver);
        return sc.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static IPluginHostServices HostWithDeviceRead(ITypedDeviceStateFeed grantedFeed)
    {
        var devices = Substitute.For<IDeviceReadAccess>();
        devices.TypedStateFeed.Returns(grantedFeed);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IDeviceReadAccess>().Returns(devices);
        return host;
    }

    [Fact]
    public async Task A_published_snapshot_flows_through_the_real_feed_to_on_event_and_fires()
    {
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);

        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("{\"fire\":true}");

        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => { fired.TrySetResult(); return Task.CompletedTask; });

        await using var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", TriggerDescriptor(), new Dictionary<string, string>(),
            "acme.trig", PluginManifestPermissions.Empty, BuildScopeFactory(feed), NullLogger.Instance);
        await proxy.StartAsync(ctx, CancellationToken.None);

        var snapshot = new TypedDeviceSnapshot(
            Guid.NewGuid(), "lamp-1", "light", Online: true,
            new Dictionary<string, JsonElement>(), DateTimeOffset.UtcNow);
        await feed.PublishAsync(snapshot, CancellationToken.None);

        await fired.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await runtime.Received().CallAsync(
            module, "on_event",
            Arg.Is<string>(j => j.Contains("\"type\":\"device-state\"") && j.Contains("lamp-1")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task After_StopAsync_a_published_snapshot_does_not_fire()
    {
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);

        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("{\"fire\":true}");

        var fireCount = 0;
        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => { Interlocked.Increment(ref fireCount); return Task.CompletedTask; });

        var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", TriggerDescriptor(), new Dictionary<string, string>(),
            "acme.trig", PluginManifestPermissions.Empty, BuildScopeFactory(feed), NullLogger.Instance);
        await using (proxy)
        {
            await proxy.StartAsync(ctx, CancellationToken.None);
            await proxy.StopAsync(CancellationToken.None);

            await feed.PublishAsync(new TypedDeviceSnapshot(
                Guid.NewGuid(), "lamp-1", "light", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UtcNow),
                CancellationToken.None);

            await Task.Delay(200);
            fireCount.Should().Be(0, "StopAsync must unsubscribe from the feed so no event fires after stop");
        }
    }
}
