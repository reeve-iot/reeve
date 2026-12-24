using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Helpers;

[PreferLocalPlacement]
internal sealed partial class HelperEvaluationGrain(
    IHelperEvaluator evaluator,
    IApplicationScopes scopes,
    IApplicationClock clock,
    ILogger<HelperEvaluationGrain> logger) : Grain, IHelperEvaluationGrain
{
    private readonly HelperEvaluationWindow window = new();
    private readonly CancellationTokenSource deactivating = new();
    private CancellationToken hostStopping;
    private Task pass = Task.CompletedTask;
    private IGrainTimer? windowEnd;

    private DateTimeOffset Now => clock.Time.GetUtcNow();

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        hostStopping = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        await deactivating.CancelAsync();
        await pass.WaitAsync(cancellationToken);
        deactivating.Dispose();
    }

    public Task InputsChangedAsync()
    {
        window.Request();
        EvaluateWhenDue();
        return Task.CompletedTask;
    }

    private void EvaluateWhenDue()
    {
        if (window.NextStart is not { } start || deactivating.IsCancellationRequested)
        {
            return;
        }

        if (hostStopping.IsCancellationRequested)
        {
            DeactivateOnIdle();
            return;
        }

        var wait = start - Now;
        if (wait <= TimeSpan.Zero)
        {
            pass = EvaluateAsync();
            return;
        }

        DelayDeactivation(wait);
        if (windowEnd is null)
        {
            windowEnd = this.RegisterGrainTimer(EndWindowAsync, new GrainTimerCreationOptions(wait, Timeout.InfiniteTimeSpan));
        }
        else
        {
            windowEnd.Change(wait, Timeout.InfiniteTimeSpan);
        }
    }

    private Task EndWindowAsync(CancellationToken cancellationToken)
    {
        EvaluateWhenDue();
        return Task.CompletedTask;
    }

    private async Task EvaluateAsync()
    {
        window.Start(Now);
        try
        {
            window.End(await evaluator.EvaluateAsync(this.GetPrimaryKey(), deactivating.Token));
        }
        catch (OperationCanceledException) when (deactivating.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            LogEvaluationFailed(logger, exception, this.GetPrimaryKey());
            window.End();
        }

        EvaluateWhenDue();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Error evaluating helper {HelperId}.")]
    private static partial void LogEvaluationFailed(ILogger logger, Exception exception, Guid helperId);
}
