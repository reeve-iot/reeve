using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Cluster;

namespace Reeve.PluginHost;

internal sealed class PoolProcess(PoolConnectSettings settings, TimeProvider timeProvider, ILoggerFactory loggerFactory, PoolExitBound exitBound)
{
    public static readonly TimeSpan BackendCallTimeout = TimeSpan.FromSeconds(15);

    public async Task<int> RunAsync(CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var revocation = new PoolRevocation(exitBound, linked);
        using var http = new HttpClient { Timeout = BackendCallTimeout };
        var backend = PoolBackendClient.ForSettings(settings, http, revocation.Request);
        var readiness = new PoolReadiness(settings.ReadyMarker, awaitsSilo: true);
        var runner = new PoolHostRunner(timeProvider, loggerFactory, exitBound, settings.FilesDirectory, readiness: readiness);
        var session = new ConnectedPoolHost(settings, timeProvider, loggerFactory, runner, new ReconnectBackoff());
        var supervisor = new PoolSiloSupervisor(
            token => PoolSilo.LaunchAsync(settings.Silo, backend, loggerFactory, token),
            readiness,
            () => new ReconnectBackoff(),
            timeProvider,
            loggerFactory.CreateLogger<PoolSiloSupervisor>());
        using var siloStop = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        var silo = supervisor.RunAsync(siloStop.Token);
        try
        {
            var exitCode = await session.RunAsync(linked.Token).ConfigureAwait(false);
            return revocation.Resolve(exitCode);
        }
        finally
        {
            await siloStop.CancelAsync().ConfigureAwait(false);
            await silo.ConfigureAwait(false);
        }
    }
}
