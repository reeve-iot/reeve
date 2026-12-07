using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.Cluster.OwnedUnits;

public sealed partial class MatterBridgeLinkOwnedUnit(
    HeldUnitKinds held,
    ILogger<MatterBridgeLinkOwnedUnit> logger) : IOwnedUnit, IMatterBridgeLinkGate
{
    public const string Key = "matter-bridge-link";

    private readonly SemaphoreSlim _gate = new(1, 1);

    private Func<CancellationToken, Task>? _onEnter;
    private Func<CancellationToken, Task>? _onExit;
    private bool _bound;

    private volatile Tenure? _tenure;

    private sealed record Tenure(OwnedContext Context, CancellationToken Stop);

    public bool IsOwner => _tenure is { } tenure && !tenure.Stop.IsCancellationRequested;

    public void EnsureOwner()
    {
        var tenure = _tenure ?? throw new OwnershipLostException("This replica holds no tenure of the Matter-bridge link.");
        if (tenure.Stop.IsCancellationRequested)
        {
            throw new OwnershipLostException();
        }

        tenure.Context.EnsureOwner();
    }

    internal Func<Task>? OnReplayBeforeEnterForTests { get; set; }

    internal Task? ReplayEnterTaskForTests { get; private set; }

    public void Bind(Func<CancellationToken, Task> onEnter, Func<CancellationToken, Task> onExit)
    {
        Tenure? replay;
        _gate.Wait(CancellationToken.None);
        try
        {
            _onEnter = onEnter;
            _onExit = onExit;
            _bound = true;
            replay = IsOwner ? _tenure : null;
        }
        finally
        {
            _gate.Release();
        }

        if (replay is null)
        {
            return;
        }

        ReplayEnterTaskForTests = Task.Run(async () =>
        {
            try
            {
                var raceHook = OnReplayBeforeEnterForTests;
                if (raceHook is not null)
                {
                    await raceHook().ConfigureAwait(false);
                }

                bool stillOwner;
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    stillOwner = ReferenceEquals(_tenure, replay) && IsOwner;
                }
                finally
                {
                    _gate.Release();
                }

                if (!stillOwner)
                {
                    LogBindReplaySkipped(logger, Key);
                    return;
                }

                await onEnter(replay.Stop).ConfigureAwait(false);
                LogLinkEnteredOnBind(logger, Key);
            }
            catch (OperationCanceledException) when (replay.Stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Matter-bridge link failed to enter on Bind; the host stays stopped until its next reconcile.");
            }
        }, CancellationToken.None);
    }

    public async Task OnAcquiredAsync(OwnedContext context, CancellationToken stop)
    {
        Func<CancellationToken, Task>? enter;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (stop.IsCancellationRequested)
            {
                return;
            }

            _tenure = new Tenure(context, stop);
            held.Add(context.Kind);
            enter = _bound ? _onEnter : null;
        }
        finally
        {
            _gate.Release();
        }

        if (enter is null)
        {
            LogTenureTakenBeforeBind(logger, Key);
            return;
        }

        try
        {
            await enter(stop).ConfigureAwait(false);
            LogLinkEntered(logger, Key);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogError(ex, "Matter-bridge link failed to enter; the host retries while this replica holds '{Key}'.", Key);
        }
    }

    public async Task OnLostAsync(OwnedContext context)
    {
        Func<CancellationToken, Task>? exit;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_tenure is not { } tenure || !ReferenceEquals(tenure.Context, context))
            {
                return;
            }

            _tenure = null;
            held.Remove(context.Kind);
            exit = _bound ? _onExit : null;
        }
        finally
        {
            _gate.Release();
        }

        if (exit is not null)
        {
            await exit(CancellationToken.None).ConfigureAwait(false);
            LogLinkExited(logger, Key);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter-bridge link Bind-replay skipped: the tenure of '{Key}' ended before the replay entered.")]
    private static partial void LogBindReplaySkipped(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter-bridge link entered on Bind (this replica held '{Key}' before the host bound).")]
    private static partial void LogLinkEnteredOnBind(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "MatterBridgeLinkOwnedUnit took the tenure of '{Key}' before the host bound; the link enters on Bind.")]
    private static partial void LogTenureTakenBeforeBind(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "MatterBridgeLinkOwnedUnit entered the link (this replica holds '{Key}').")]
    private static partial void LogLinkEntered(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "MatterBridgeLinkOwnedUnit exited the link (the tenure of '{Key}' ended).")]
    private static partial void LogLinkExited(ILogger logger, string key);
}
