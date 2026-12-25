using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Python;

namespace Reeve.PluginHost;

internal delegate Task<IPoolSiloRun> PoolSiloLauncher(PoolBackendClient backend, CancellationToken cancellationToken);

internal sealed partial class PoolProcess
{
    public static readonly TimeSpan BackendCallTimeout = TimeSpan.FromSeconds(15);

    private readonly PoolConnectSettings settings;
    private readonly TimeProvider timeProvider;
    private readonly ILoggerFactory loggerFactory;
    private readonly PoolExitBound exitBound;
    private readonly PoolAdvertisementChoice.Advertised advertisement;
    private readonly PoolSiloLauncher? launcher;
    private readonly HttpMessageHandler? backendHandler;

    private PoolProcess(PoolConnectSettings settings, PoolAdvertisementChoice.Advertised advertisement, TimeProvider timeProvider, ILoggerFactory loggerFactory, PoolExitBound exitBound, PoolSiloLauncher? launcher, HttpMessageHandler? backendHandler)
    {
        this.backendHandler = backendHandler;
        this.launcher = launcher;
        this.advertisement = advertisement;
        this.settings = settings;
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
        var readiness = new PoolReadiness();
        await using var health = await PoolHealthServer.StartAsync(settings.Health.Port, readiness, linked.Token).ConfigureAwait(false);
        using var stopping = linked.Token.Register(() => exitBound.Arm(PoolHostExitCodes.Ok));
        await using var python = PythonRuntime.Of(settings.Python, timeProvider, logger, linked.Token);
        if (python is null)
        {
            new PythonFolder(settings.Python.Folder, logger).Clear();
        }
        else
        {
            await python.PrepareAsync().ConfigureAwait(false);
        }

        var native = settings.Native with { PoolId = settings.PoolId, Python = python };
        var launch = launcher ?? ((client, cancellationToken) => PoolSilo.LaunchAsync(settings.Silo, advertisement, client, settings.FilesDirectory, native, loggerFactory, cancellationToken));
        var supervisor = new PoolSiloSupervisor(
            token => launch(backend, token),
            readiness,
            () => new ReconnectBackoff(),
            timeProvider,
            loggerFactory.CreateLogger<PoolSiloSupervisor>());
        await supervisor.RunAsync(linked.Token).ConfigureAwait(false);
        var exitCode = revocation.Resolve(PoolHostExitCodes.Ok);
        LogEnds(logger, settings.PoolId, exitCode);
        return exitCode;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool {PoolId} has stopped and ends with exit code {ExitCode}.")]
    private static partial void LogEnds(ILogger logger, string poolId, int exitCode);
}
