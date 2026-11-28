using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class RecoveryRestartRelayHandlerTests
{
    [Fact]
    public async Task Start_serves_the_restart_kind_on_the_relay_and_dispose_withdraws_it_once()
    {
        var registration = Substitute.For<IDisposable>();
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.Handle(RecoveryRestartCoordinator.RestartRequestKind, Arg.Any<Func<string, CancellationToken, Task<string>>>()).Returns(registration);
        var handler = new RecoveryRestartRelayHandler(CreateCoordinator(relay), relay);

        await handler.StartAsync(CancellationToken.None);
        registration.DidNotReceive().Dispose();
        handler.Dispose();
        handler.Dispose();

        registration.Received(1).Dispose();
    }

    [Fact]
    public async Task StopAsync_after_dispose_completes()
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
        var handler = new RecoveryRestartRelayHandler(CreateCoordinator(relay), relay);
        await handler.StartAsync(CancellationToken.None);

        handler.Dispose();

        await handler.StopAsync(CancellationToken.None);
    }

    private static RecoveryRestartCoordinator CreateCoordinator(IReplicaRequestRelay relay) => new(
        Substitute.For<IRecoveryReplicaIdentity>(),
        Substitute.For<IReplicaIdentity>(),
        Substitute.For<IReplicaBootStateStore>(),
        Substitute.For<IRunningReplicas>(),
        relay,
        Substitute.For<IRecoveryHostTerminator>(),
        DeploymentCapabilities.All,
        NullLogger<RecoveryRestartCoordinator>.Instance);
}
