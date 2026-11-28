using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadMetricsInitializer(WorkloadMetrics metrics, IServiceScopeFactory scopeFactory)
    : IHostedService
{
    private readonly WorkloadMetrics metrics = metrics;
    private readonly IServiceScopeFactory scopeFactory = scopeFactory;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        metrics.SetCountProvider(CountByState);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private IReadOnlyDictionary<WorkloadInstanceState, int> CountByState()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
            return repo.CountByStateAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            return new Dictionary<WorkloadInstanceState, int>();
        }
    }
}
