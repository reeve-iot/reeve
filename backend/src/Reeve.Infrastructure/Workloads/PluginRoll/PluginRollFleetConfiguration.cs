using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed class PluginRollFleetConfiguration(
    IOptions<PluginRollOptions> roll,
    IOwnershipCoordinationMode coordination,
    ILogger<PluginRollFleetConfiguration> logger) : IPluginRollFleetGate, IHealthCheck, IHostedService
{
    private string? Problem => coordination.IsClustered && roll.Value.FleetSize is null
        ? $"{PluginRollOptions.SectionName}:FleetSize is required when Coordination:Clustered is true."
        : null;

    public bool TryRefuse([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? refusal)
    {
        refusal = Problem is { } problem
            ? $"{problem} Set it to the number of replicas on every replica and restart them, then try again. Nothing was changed."
            : null;
        return refusal is not null;
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(Problem is { } problem
            ? HealthCheckResult.Degraded(problem)
            : HealthCheckResult.Healthy("Plugin roll fleet configuration is usable."));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Problem is { } problem)
            logger.LogWarning("{Problem} Plugin updates are refused until it is configured.", problem);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
