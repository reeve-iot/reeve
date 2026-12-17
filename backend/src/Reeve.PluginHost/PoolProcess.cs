using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Cluster;

namespace Reeve.PluginHost;

internal delegate Task<IPoolSiloRun> PoolSiloLauncher(PoolBackendClient backend, CancellationToken cancellationToken);

internal sealed partial class PoolProcess
{
    public static readonly TimeSpan BackendCallTimeout = TimeSpan.FromSeconds(15);

    private readonly PoolConnectSettings settings;
    private readonly PoolAdvertisementChoice.Advertised advertisement;
    private readonly TimeProvider timeProvider;
    private readonly ILoggerFactory loggerFactory;
    private readonly PoolExitBound exitBound;
    private readonly PoolSiloLauncher launcher;
    private readonly HttpMessageHandler? backendHandler;

    private PoolProcess(PoolConnectSettings settings, PoolAdvertisementChoice.Advertised advertisement, TimeProvider timeProvider, ILoggerFactory loggerFactory, PoolExitBound exitBound, PoolSiloLauncher? launcher, HttpMessageHandler? backendHandler)
    {
        this.backendHandler = backendHandler;
        this.launcher = launcher ?? ((backend, cancellationToken) => PoolSilo.LaunchAsync(settings.Silo, advertisement, backend, settings.FilesDirectory, loggerFactory, cancellationToken));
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
        PoolSiloLauncher? launcher,
        HttpMessageHandler? backendHandler,
        [NotNullWhen(true)] out PoolProcess? process,
        [NotNullWhen(false)] out string? error)
    {
        process = null;
        error = null;
        switch (PoolAdvertisement.Choose(settings.Silo, hostAddresses))
        {
            case PoolAdvertisementChoice.Advertised advertised:
                process = new PoolProcess(settings, advertised, timeProvider, loggerFactory, exitBound, launcher, backendHandler);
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
        using var http = backendHandler is null ? new HttpClient { Timeout = BackendCallTimeout } : new HttpClient(backendHandler, disposeHandler: false) { Timeout = BackendCallTimeout };
        var backend = PoolBackendClient.ForSettings(settings, http, revocation.Request);
        var readiness = new PoolReadiness(settings.ReadyMarker);
        using var siloStop = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        var runner = new PoolHostRunner(timeProvider, loggerFactory, exitBound, settings.FilesDirectory, readiness: readiness, sessionEnded: () => _ = siloStop.CancelAsync());
        var session = new ConnectedPoolHost(settings, timeProvider, loggerFactory, runner, new ReconnectBackoff());
        var supervisor = new PoolSiloSupervisor(
            token => launcher(backend, token),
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
