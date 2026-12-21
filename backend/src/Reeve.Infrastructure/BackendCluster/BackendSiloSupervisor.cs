using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Application.Bootstrap;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed partial class BackendSiloSupervisor : BackgroundService
{
    private readonly Func<CancellationToken, Task<IBackendSiloRun>> launch;
    private readonly BackendClusterGate gate;
    private readonly ISafeModeState safeMode;
    private readonly IHostApplicationLifetime lifetime;
    private readonly Func<ReconnectBackoff> newBackoff;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;

    public BackendSiloSupervisor(
        BackendSiloLauncher launcher,
        BackendClusterGate gate,
        ISafeModeState safeMode,
        IHostApplicationLifetime lifetime,
        ILogger<BackendSiloSupervisor> logger)
        : this(launcher.LaunchAsync, gate, safeMode, lifetime, () => new ReconnectBackoff(), TimeProvider.System, logger)
    {
    }

    internal BackendSiloSupervisor(
        Func<CancellationToken, Task<IBackendSiloRun>> launch,
        BackendClusterGate gate,
        ISafeModeState safeMode,
        IHostApplicationLifetime lifetime,
        Func<ReconnectBackoff> newBackoff,
        TimeProvider timeProvider,
        ILogger logger)
    {
        this.launch = launch;
        this.gate = gate;
        this.safeMode = safeMode;
        this.lifetime = lifetime;
        this.newBackoff = newBackoff;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (safeMode.IsActive)
        {
            LogSafeMode(logger);
            return;
        }

        if (!await WaitForApplicationStartedAsync(stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        var backoff = newBackoff();
        while (!stoppingToken.IsCancellationRequested)
        {
            var attempt = await AttemptAsync(stoppingToken).ConfigureAwait(false);
            if (attempt is SiloAttempt.Stopped)
            {
                return;
            }

            var failed = (SiloAttempt.Failed)attempt;
            backoff = failed.WasUp ? newBackoff() : backoff;
            if (!await WaitAsync(failed.Reason, backoff.NextDelay(), stoppingToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private async Task<bool> WaitForApplicationStartedAsync(CancellationToken stop)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var onStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await using var onStop = stop.Register(() => started.TrySetCanceled(stop));
        try
        {
            await started.Task.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<SiloAttempt> AttemptAsync(CancellationToken stop)
    {
        IBackendSiloRun? silo = null;
        var up = false;
        SiloAttempt outcome;
        try
        {
            silo = await launch(stop).ConfigureAwait(false);
            gate.Up(silo.Grains);
            up = true;
            await silo.Ended.WaitAsync(stop).ConfigureAwait(false);
            outcome = new SiloAttempt.Failed("the silo ended on its own", up);
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            outcome = new SiloAttempt.Stopped();
        }
        catch (Exception exception)
        {
            outcome = new SiloAttempt.Failed($"{exception.GetType().Name}: {exception.Message}", up);
        }

        gate.Restarting(outcome is SiloAttempt.Failed failed ? failed.Reason : "the replica is stopping");
        if (silo is not null)
        {
            await silo.DisposeAsync().ConfigureAwait(false);
        }

        return outcome;
    }

    private async Task<bool> WaitAsync(string reason, TimeSpan delay, CancellationToken stop)
    {
        LogAttemptFailed(logger, reason, (long)delay.TotalMilliseconds);
        try
        {
            await Task.Delay(delay, timeProvider, stop).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica runs in safe mode and starts no silo of the backend cluster.")]
    private static partial void LogSafeMode(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This replica has no Orleans silo in the backend cluster: {Reason}. The next attempt is in {DelayMilliseconds} ms.")]
    private static partial void LogAttemptFailed(ILogger logger, string reason, long delayMilliseconds);

    private abstract record SiloAttempt
    {
        private SiloAttempt()
        {
        }

        public sealed record Stopped : SiloAttempt;

        public sealed record Failed(string Reason, bool WasUp) : SiloAttempt;
    }
}
