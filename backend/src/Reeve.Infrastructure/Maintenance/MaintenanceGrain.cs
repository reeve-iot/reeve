using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Maintenance;

[Reentrant]
internal sealed class MaintenanceGrain(
    IApplicationClock clock,
    IApplicationScopes scopes,
    ILogger<MaintenanceGrain> logger) : HomeSingletonGrain(clock, logger), IMaintenanceGrain
{
    private static readonly TimeSpan FirstRunsWithin = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, MaintenanceStepLine> lines = new(StringComparer.Ordinal);
    private CancellationTokenSource? stopSteps;

    public Task<StepRun> RunNowAsync(string name) =>
        lines.TryGetValue(name, out var line) ? line.RunFreshAsync() : Task.FromResult<StepRun>(new StepRun.UnknownStep());

    public Task StartNowAsync(string name)
    {
        if (!lines.TryGetValue(name, out var line))
        {
            throw new ArgumentException($"No background step is named '{name}'.", nameof(name));
        }

        line.RunFreshAsync().Ignore();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StepStatus>> GetStatusAsync() =>
        Task.FromResult<IReadOnlyList<StepStatus>>([.. lines.Values.Select(line => line.Status).OrderBy(status => status.Name, StringComparer.Ordinal)]);

    protected override void Configure()
    {
        using var scope = scopes.Open();
        stopSteps = CancellationTokenSource.CreateLinkedTokenSource(
            scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        var definitions = scope.ServiceProvider.GetServices<MaintenanceStepDefinition>().ToList();
        foreach (var (index, definition) in definitions.Index())
        {
            var line = new MaintenanceStepLine(definition, scopes, clock.Time, stopSteps.Token, logger);
            var timer = this.RegisterGrainTimer(
                line.RunDueAsync,
                new GrainTimerCreationOptions(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan) { Interleave = true });
            lines.Add(definition.Name, line);
            line.Start(FirstRunsWithin * index / definitions.Count, delay => timer.Change(delay, Timeout.InfiniteTimeSpan));
        }

        Every("alerts of removed steps", TimeSpan.FromDays(1), ClearAlertsOfRemovedStepsAsync);
    }

    protected override Task OnStoppingAsync(DeactivationReason reason, CancellationToken cancellationToken) =>
        stopSteps?.CancelAsync() ?? Task.CompletedTask;

    private async Task ClearAlertsOfRemovedStepsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        await scope.ServiceProvider.GetRequiredService<MaintenanceStepAlert>().ClearRemovedStepsAsync(lines.Keys, cancellationToken);
    }
}
