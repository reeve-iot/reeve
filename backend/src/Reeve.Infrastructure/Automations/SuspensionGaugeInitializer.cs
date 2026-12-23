#pragma warning disable RWMACHINE001
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

public sealed class SuspensionGaugeInitializer(
    DomainMetrics metrics,
    IServiceScopeFactory scopeFactory,
    ILogger<SuspensionGaugeInitializer> logger) : IHostedService
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    private int unreadable;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        metrics.SetSuspensionCountProvider(CountByKind);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static void Add(Dictionary<string, int> counts, string? label, int count)
    {
        if (label is not null)
            counts[label] = counts.GetValueOrDefault(label) + count;
    }

    private static string? LabelOfParked(string kind) => kind switch
    {
        nameof(MachineRunParkedKind.Sleep) => DomainMetrics.SuspensionKindLabel.Sleep,
        nameof(MachineRunParkedKind.Trigger) => DomainMetrics.SuspensionKindLabel.Trigger,
        nameof(MachineRunParkedKind.Recheck) => DomainMetrics.SuspensionKindLabel.Template,
        _ => null,
    };

    private sealed record ParkedRuns(string Kind, int Count);

    private IReadOnlyDictionary<string, int>? CountByKind()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            db.Database.SetCommandTimeout(ReadTimeout);

            var rows = db.WorkflowSuspensions
                .AsNoTracking()
                .Where(s => s.Status == WorkflowSuspensionStatus.Suspended)
                .GroupBy(s => s.Kind)
                .Select(group => new { Kind = group.Key, Count = group.Count() })
                .ToList();

            var parked = db.Database.SqlQueryRaw<ParkedRuns>(
                    """
                    SELECT parked_kind AS "Kind", COUNT(*)::int AS "Count" FROM automation.machine_runs
                    WHERE state = 'Parked' GROUP BY parked_kind
                    """)
                .ToList();

            var counts = new Dictionary<string, int>();
            foreach (var row in rows)
            {
                Add(counts, DomainMetrics.SuspensionKindLabel.Of(row.Kind), row.Count);
            }

            foreach (var row in parked)
            {
                Add(counts, LabelOfParked(row.Kind), row.Count);
            }

            Interlocked.Exchange(ref unreadable, 0);
            return counts;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref unreadable, 1) == 0)
                logger.LogWarning(ex, "Could not read the active-suspension counts; the gauge reports nothing until it can");

            return null;
        }
    }
}
