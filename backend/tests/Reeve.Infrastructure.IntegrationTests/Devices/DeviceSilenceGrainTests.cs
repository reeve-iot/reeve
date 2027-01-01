using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceSilenceGrainTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task The_home_watches_for_silent_devices_once_the_cluster_is_up()
    {
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var devices = Substitute.For<IConfigView<DeviceState>>();
        devices.TryGet().Returns(_ =>
        {
            looked.TrySetResult();
            return null;
        });
        await using var cluster = await BackendTestCluster.StartAsync(1, services =>
        {
            var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
            services.AddSingleton(new DeviceSilenceWatch(
                devices,
                new DeviceIngestViewCache(
                    scopes, Substitute.For<ISystemClock>(), new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
                    new DeviceIngestViewPending(), new FakeDeviceView()),
                Substitute.For<ILiveDeviceStates>(), Substitute.For<ISystemClock>(),
                Options.Create(new AutomationFreshnessOptions()), scopes, NullLogger<DeviceSilenceWatch>.Instance));
            services.AddBackendSiloService<DeviceSilenceWatch>();
        });

        await cluster.Silos[0].Grains.GetGrain<IDeviceSilenceGrain>(0).EnsureRunning();

        await looked.Task.WaitAsync(Generous);
    }
}
