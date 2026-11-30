using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class ModuleSwapBootAnnouncerTests
{
    [Fact]
    public async Task Starting_announces_everything_this_replica_has_loaded()
    {
        var reporter = Substitute.For<IModuleSwapReporter>();
        using var cts = new CancellationTokenSource();

        var startup = new PluginStartupState();
        startup.MarkSettled();
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reporter.AnnounceAllLoadedAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            announced.TrySetResult();
            return Task.CompletedTask;
        });

        await Announcer(reporter, startup).StartAsync(cts.Token);
        await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await reporter.Received(1).AnnounceAllLoadedAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stopping_announces_nothing()
    {
        var reporter = Substitute.For<IModuleSwapReporter>();

        await Announcer(reporter, new PluginStartupState()).StopAsync(CancellationToken.None);

        reporter.ReceivedCalls().Should().BeEmpty();
    }

    private static ModuleSwapBootAnnouncer Announcer(IModuleSwapReporter reporter, PluginStartupState startup) =>
        new(reporter, Records(), startup, NullLogger<ModuleSwapBootAnnouncer>.Instance);

    private static PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        return new PluginRuntimeRecords(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new NativeBootLedger(), new SafeModeState(false, null), identity, new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>()),
            Substitute.For<ISystemClock>(), lifetime);
    }
}
