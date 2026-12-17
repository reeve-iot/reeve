using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Cluster;

namespace Reeve.PluginHost;

internal sealed partial class PoolProcess
{
    public static readonly TimeSpan BackendCallTimeout = TimeSpan.FromSeconds(15);

    private readonly PoolConnectSettings settings;
    private readonly PoolAdvertisementChoice.Advertised advertisement;
    private readonly TimeProvider timeProvider;
    private readonly ILoggerFactory loggerFactory;
    private readonly PoolExitBound exitBound;

    private PoolProcess(PoolConnectSettings settings, PoolAdvertisementChoice.Advertised advertisement, TimeProvider timeProvider, ILoggerFactory loggerFactory, PoolExitBound exitBound)
    {
        this.settings = settings;
        this.advertisement = advertisement;
        this.timeProvider = timeProvider;
        this.loggerFactory = loggerFactory;
        this.exitBound = exitBound;
    }

    public static bool TryCreate(
        PoolConnectSettings settings,
        IEnumerable<IPAddress> hostAddresses,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        PoolExitBound exitBound,
        [NotNullWhen(true)] out PoolProcess? process,
        [NotNullWhen(false)] out string? error)
    {
        process = null;
        error = null;
        switch (PoolAdvertisement.Choose(settings.Silo, hostAddresses))
        {
            case PoolAdvertisementChoice.Advertised advertised:
                process = new PoolProcess(settings, advertised, timeProvider, loggerFactory, exitBound);
                return true;
            default:
                error = PoolAdvertisementChoice.NoAddress.Text;
                return false;
        }
    }

    public async Task<int> RunAsync(CancellationToken stop)
    {
        var logger = loggerFactory.CreateLogger<PoolProcess>();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var revocation = new PoolRevocation(exitBound, linked, logger);
        using var http = new HttpClient { Timeout = BackendCallTimeout };
        var backend = PoolBackendClient.ForSettings(settings, http, revocation.Request);
        var readiness = new PoolReadiness(settings.ReadyMarker);
        using var siloStop = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        var runner = new PoolHostRunner(timeProvider, loggerFactory, exitBound, settings.FilesDirectory, readiness: readiness, sessionEnded: () => siloStop.Cancel());
        var session = new ConnectedPoolHost(settings, timeProvider, loggerFactory, runner, new ReconnectBackoff());
        var supervisor = new PoolSiloSupervisor(
            token => PoolSilo.LaunchAsync(settings.Silo, advertisement, backend, loggerFactory, token),
            readiness,
            () => new ReconnectBackoff(),
            timeProvider,
            loggerFactory.CreateLogger<PoolSiloSupervisor>());
        var silo = supervisor.RunAsync(siloStop.Token);
        int sessionExitCode;
        try
        {
            sessionExitCode = await session.RunAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            await siloStop.CancelAsync().ConfigureAwait(false);
            await silo.ConfigureAwait(false);
        }

        var exitCode = revocation.Resolve(sessionExitCode);
        LogEnds(logger, settings.PoolId, exitCode);
        return exitCode;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool {PoolId} has stopped and ends with exit code {ExitCode}.")]
    private static partial void LogEnds(ILogger logger, string poolId, int exitCode);
}
