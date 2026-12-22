using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;

namespace Reeve.Infrastructure.Plugins.DemoContent;

[KeepAlive, PreferLocalPlacement]
internal sealed partial class DemoContentGrain(
    [PersistentState("demoContent")] IPersistentState<DemoContentState> state,
    IApplicationScopes scopes,
    IApplicationClock clock,
    ILogger<DemoContentGrain> logger) : Grain, IDemoContentGrain
{
    private readonly CancellationTokenSource deactivating = new();
    private Task run = Task.CompletedTask;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        if (state.State.Latest is { IsActive: true } interrupted)
        {
            await SaveAsync(interrupted.Interrupted(Now));
        }
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        await deactivating.CancelAsync();
        await run.WaitAsync(cancellationToken);
        deactivating.Dispose();
    }

    public async Task<DemoContentRun> StartAsync(DemoContentTarget target)
    {
        if (state.State.Latest is { IsActive: true } active)
        {
            return active;
        }

        await run;
        var previous = state.State.Latest;
        var started = DemoContentRun.Start(Now);
        try
        {
            await SaveAsync(started);
        }
        catch
        {
            state.State.Latest = previous;
            throw;
        }

        run = RunAsync(started, target);
        return started;
    }

    public Task<DemoContentRun?> GetLatestAsync() => Task.FromResult(state.State.Latest);

    private DateTimeOffset Now => clock.Time.GetUtcNow();

    private async Task RunAsync(DemoContentRun started, DemoContentTarget target)
    {
        try
        {
            await SaveAsync(started with { State = DemoContentRunState.Running });
            state.State.Latest = await SeedAsync(started, target);
        }
        catch (Exception exception)
        {
            LogRunBroke(logger, exception, started.RunId);
            state.State.Latest = started.Broken(exception.Message, Now);
        }

        try
        {
            await state.WriteStateAsync();
        }
        catch (Exception exception)
        {
            LogResultNotStored(logger, exception, started.RunId);
        }
    }

    private async Task<DemoContentRun> SeedAsync(DemoContentRun started, DemoContentTarget target)
    {
        await using var scope = scopes.Open();
        var services = scope.ServiceProvider;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping, deactivating.Token);
        try
        {
            var result = await Task.Run(
                () => services.GetRequiredService<DemoContentRunner>().RunAsync(started.RunId, target, stop.Token), stop.Token);
            return started.Ended(result, Now);
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            return started.Interrupted(Now);
        }
    }

    private Task SaveAsync(DemoContentRun latest)
    {
        state.State.Latest = latest;
        return state.WriteStateAsync();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Demo-content run {RunId} failed.")]
    private static partial void LogRunBroke(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The result of demo-content run {RunId} could not be stored; after a restart the run reads as interrupted.")]
    private static partial void LogResultNotStored(ILogger logger, Exception exception, Guid runId);
}
