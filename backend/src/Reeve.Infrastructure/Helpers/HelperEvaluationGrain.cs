using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Helpers;

[PreferLocalPlacement]
internal sealed partial class HelperEvaluationGrain(
    IHelperEvaluator evaluator,
    IApplicationScopes scopes,
    IApplicationClock clock,
    ISiloStatusOracle silos,
    ILogger<HelperEvaluationGrain> logger) : Grain, IHelperEvaluationGrain, IGrainMigrationParticipant
{
    private const string WaitingRequest = "waitingRequest";

    private readonly HelperEvaluationWindow window = new(clock.Time);
    private readonly CancellationTokenSource deactivating = new();
    private CancellationToken hostStopping;
    private Task pass = Task.CompletedTask;
    private IGrainTimer? windowEnd;
    private bool hasMoved;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        hostStopping = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        EvaluateWhenDue();
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        await deactivating.CancelAsync();
        await pass.WaitAsync(cancellationToken);
        deactivating.Dispose();
    }

    public void OnDehydrate(IDehydrationContext dehydrationContext) => dehydrationContext.TryAddValue(WaitingRequest, true);

    public void OnRehydrate(IRehydrationContext rehydrationContext)
    {
        if (rehydrationContext.TryGetValue(WaitingRequest, out bool isWaiting) && isWaiting)
        {
            hasMoved = true;
            window.Request();
        }
    }

    public Task InputsChangedAsync()
    {
        window.Request();
        EvaluateWhenDue();
        return Task.CompletedTask;
    }

    private void EvaluateWhenDue()
    {
        if (window.Wait is not { } wait || deactivating.IsCancellationRequested)
        {
            return;
        }

        if (hostStopping.IsCancellationRequested)
        {
            LeaveStoppingReplica();
        }
        else if (wait == TimeSpan.Zero)
        {
            pass = EvaluateAsync();
        }
        else
        {
            EvaluateAfter(wait);
        }
    }

    private void LeaveStoppingReplica()
    {
        var others = silos.GetApproximateSiloStatuses(onlyActive: true).Keys.Where(silo => !silo.Equals(silos.SiloAddress)).ToArray();
        if (hasMoved || others.Length == 0)
        {
            DeactivateOnIdle();
            return;
        }

        RequestContext.Set(IPlacementDirector.PlacementHintKey, others[Random.Shared.Next(others.Length)]);
        try
        {
            MigrateOnIdle();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private void EvaluateAfter(TimeSpan wait)
    {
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
        hasMoved = false;
        window.Start();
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
