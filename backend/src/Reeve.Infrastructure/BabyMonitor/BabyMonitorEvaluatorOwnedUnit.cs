using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorEvaluatorOwnedUnit(BabyMonitorEvaluator evaluator, BabyMonitorPictureProbeLoop probes, BabyMonitorPictureBoard board, IOptions<BabyMonitorOptions> options, ILogger<BabyMonitorEvaluatorOwnedUnit> logger, TimeProvider time) : IOwnedUnit
{
    public const string Key = "baby-monitor";
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_loop is { IsCompleted: false }) return Task.CompletedTask;
            board.Clear();
            evaluator.ResetRun();
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _stop.Token;
            _loop = Task.WhenAll(Task.Run(() => RunAsync(token), token), Task.Run(() => probes.RunAsync(token), token));
        }
        return Task.CompletedTask;
    }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? loop; lock (_gate) { _stop?.Cancel(); loop = _loop; }
        try
        {
            if (loop is not null) await WaitForLoopAsync(loop, cancellationToken);
        }
        finally
        {
            lock (_gate) { _stop?.Dispose(); _stop = null; _loop = null; }
        }
    }
    private static async Task WaitForLoopAsync(Task loop, CancellationToken cancellationToken)
    {
        try
        {
            await loop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { await loop; }
            catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException) { }
    }
    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.EvaluatorTickMilliseconds), time);
        while (!ct.IsCancellationRequested)
        {
            try { await evaluator.RunTickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Baby monitor evaluator tick failed."); }
            try { if (!await timer.WaitForNextTickAsync(ct)) break; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }
}
