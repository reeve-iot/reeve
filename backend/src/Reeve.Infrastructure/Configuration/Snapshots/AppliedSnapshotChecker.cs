using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed record AppliedSnapshotCheckSchedule(TimeSpan Interval, TimeSpan Budget)
{
    public static AppliedSnapshotCheckSchedule Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15));

    public static readonly TimeSpan AbandonGrace = TimeSpan.FromSeconds(5);
}

internal sealed class AppliedSnapshotChecker(
    IEnumerable<IAppliedSnapshotDeclaration> declarations,
    AppliedSnapshotCheckSchedule schedule,
    TimeProvider time,
    ILogger<AppliedSnapshotChecker> logger) : BackgroundService
{
    private readonly IReadOnlyList<IAppliedSnapshotDeclaration> declarations = declarations.ToArray();

    public Task CheckAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(declarations.Select(declaration => CheckOneAsync(declaration, cancellationToken)));

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(declarations.Select(declaration => Task.Run(() => RunAsync(declaration, stoppingToken), CancellationToken.None)));

    private async Task RunAsync(IAppliedSnapshotDeclaration declaration, CancellationToken stop)
    {
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void OnChanged() => changes.Writer.TryWrite(true);
        declaration.Changed += OnChanged;
        try
        {
            Task? abandoned = null;
            string? abandonedSha = null;
            while (!stop.IsCancellationRequested)
            {
                if (abandoned is { IsCompleted: false } && string.Equals(declaration.CandidateSha, abandonedSha, StringComparison.Ordinal))
                {
                    logger.LogWarning("The check of the declaration of {Feature} is still running after it was abandoned, so no new check of the same declaration is started.", declaration.Feature);
                }
                else
                {
                    abandonedSha = declaration.CandidateSha;
                    abandoned = await CheckOneAsync(declaration, stop).ConfigureAwait(false);
                }

                await WaitAsync(changes.Reader, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            declaration.Changed -= OnChanged;
        }
    }

    private async Task<Task?> CheckOneAsync(IAppliedSnapshotDeclaration declaration, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = new CancellationTokenSource(schedule.Budget, time);
            using var abandon = new CancellationTokenSource(schedule.Budget + AppliedSnapshotCheckSchedule.AbandonGrace, time);
            using var give = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, abandon.Token);
            var call = declaration.CheckAsync(deadline.Token, abandon.Token, cancellationToken);
            try
            {
                await call.WaitAsync(give.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (abandon.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("The check of the declaration of {Feature} did not answer within its budget and was abandoned; no new check of the same declaration starts until it ends.", declaration.Feature);
                _ = call.ContinueWith(static task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return call;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The references of the declaration of {Feature} were not checked ({ExceptionType}); the next check tries again.", declaration.Feature, exception.GetType().Name);
        }

        return null;
    }

    private async Task WaitAsync(ChannelReader<bool> changes, CancellationToken stop)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var elapsed = Task.Delay(schedule.Interval, time, wake.Token);
        var changed = changes.WaitToReadAsync(wake.Token).AsTask();
        await Task.WhenAny(elapsed, changed).ConfigureAwait(false);
        await wake.CancelAsync().ConfigureAwait(false);
        changes.TryRead(out _);
        await Task.WhenAll(elapsed, changed).ContinueWith(_ => { }, CancellationToken.None).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
    }
}
