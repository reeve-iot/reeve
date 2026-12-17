using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginPoolStateReconcilerDeferredTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_deferred_step_closes_the_revoked_sessions_with_the_hashes_of_its_state_and_the_superseded_token()
    {
        var sessions = Substitute.For<IExternalPoolSessions>();
        var services = new ServiceCollection().AddSingleton(sessions).AddSingleton(Substitute.For<IPoolClientIntake>()).BuildServiceProvider();
        var reconciler = new PluginPoolStateReconciler(null!, services);
        var state = PluginPoolState.Build([new PluginPool("garage", "Garage", "hash-garage", Now)], null);
        using var superseded = new CancellationTokenSource();

        await reconciler.ResultOf(state).Deferred!(Substitute.For<IGeneration>(), superseded.Token);

        await sessions.Received(1).CloseRevokedAsync(
            Arg.Is<IReadOnlyDictionary<string, string>>(hashes => hashes.Count == 1 && hashes["garage"] == "hash-garage"),
            superseded.Token);
    }

    [Fact]
    public async Task The_deferred_step_offers_the_hashes_of_its_state_to_the_pool_clients()
    {
        var intake = Substitute.For<IPoolClientIntake>();
        var services = new ServiceCollection().AddSingleton(Substitute.For<IExternalPoolSessions>()).AddSingleton(intake).BuildServiceProvider();
        var reconciler = new PluginPoolStateReconciler(null!, services);
        var state = PluginPoolState.Build([new PluginPool("garage", "Garage", "hash-garage", Now), new PluginPool("edge", "Edge", "hash-edge", Now)], null);

        await reconciler.ResultOf(state).Deferred!(Substitute.For<IGeneration>(), CancellationToken.None);

        intake.Received(1).Offer(Arg.Is<IReadOnlyDictionary<string, string>>(hashes => hashes.Count == 2 && hashes["garage"] == "hash-garage" && hashes["edge"] == "hash-edge"));
    }
}
