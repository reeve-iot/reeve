using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Repairs;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads;

internal sealed class WorkloadDiagnosticsSinkFactory : IWorkloadDiagnosticsSinkFactory, IPluginRollAlertClearer
{
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ISystemClock clock;
    private readonly ILoggerFactory loggerFactory;
    private readonly ISystemAlertBus alertBus;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, IWorkloadDiagnosticsSink> cache = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, PluginIssueRegistry> registries = new();

    public WorkloadDiagnosticsSinkFactory(
        IServiceScopeFactory scopeFactory,
        ISystemClock clock,
        ILoggerFactory loggerFactory,
        ISystemAlertBus alertBus)
    {
        this.scopeFactory = scopeFactory;
        this.clock = clock;
        this.loggerFactory = loggerFactory;
        this.alertBus = alertBus;
    }

    public IWorkloadDiagnosticsSink Create(Guid instanceId) =>
        cache.GetOrAdd(instanceId, id => new Sink(GetRegistry(id)));

    public Task ClearRollAsync(Guid instanceId, string code, Guid intentId, CancellationToken cancellationToken) =>
        GetRegistry(instanceId).ClearRollIssueAsync(code, intentId, cancellationToken);

    private PluginIssueRegistry GetRegistry(Guid instanceId) => registries.GetOrAdd(instanceId, id => new PluginIssueRegistry(
        id,
        scopeFactory,
        clock,
        loggerFactory.CreateLogger($"WorkloadRepairs.{id:N}.IssueRegistry"),
        alertBus));

    public void Prune(IEnumerable<Guid> liveInstanceIds)
    {
        if (cache.IsEmpty)
        {
            return;
        }

        var live = liveInstanceIds as HashSet<Guid> ?? liveInstanceIds.ToHashSet();
        foreach (var id in cache.Keys)
        {
            if (!live.Contains(id))
            {
                cache.TryRemove(id, out _);
            }
        }

        foreach (var id in registries.Keys)
        {
            if (!live.Contains(id)) registries.TryRemove(id, out _);
        }
    }

    internal static IWorkloadDiagnosticsSink SinkOver(IPluginIssueRegistry registry) => new Sink(registry);

    private sealed class Sink(IPluginIssueRegistry registry) : IWorkloadDiagnosticsSink
    {
        public Task RaiseAsync(WorkloadDiagnostic diagnostic, CancellationToken cancellationToken = default)
            => registry.RaiseIssueAsync(
                diagnostic.Code,
                Map(diagnostic.Severity),
                diagnostic.Message,
                diagnostic.FixHint,
                diagnostic.RepairFlowId,
                diagnostic.Metadata,
                cancellationToken);

        public Task ClearAsync(string code, CancellationToken cancellationToken = default)
            => registry.ClearIssueAsync(code, cancellationToken);

    }

    internal static IssueSeverity Map(WorkloadDiagnosticSeverity severity) => severity switch
    {
        WorkloadDiagnosticSeverity.Info => IssueSeverity.Info,
        WorkloadDiagnosticSeverity.Warning => IssueSeverity.Warning,
        WorkloadDiagnosticSeverity.Error => IssueSeverity.Error,
        WorkloadDiagnosticSeverity.Critical => IssueSeverity.Critical,
        _ => IssueSeverity.Error,
    };
}

internal sealed class WorkloadDiagnosticsAnnouncer(ISystemAlertBus alertBus, IWorkloadClock clock)
    : IWorkloadDiagnosticsAnnouncer
{
    public Task AnnounceAsync(WorkloadDiagnostic diagnostic, CancellationToken cancellationToken = default)
        => alertBus.PublishAsync(
            new RepairsIssueRaisedEvent(
                DeterministicIssueId(diagnostic.Code),
                PluginInstanceId: Guid.Empty,
                Code: diagnostic.Code,
                Severity: WorkloadDiagnosticsSinkFactory.Map(diagnostic.Severity).ToString(),
                Message: diagnostic.Message,
                FixHint: diagnostic.FixHint,
                RepairFlowId: diagnostic.RepairFlowId,
                RaisedAtUtc: clock.UtcNow),
            cancellationToken);

    internal static Guid DeterministicIssueId(string code)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(code));
        return new Guid(bytes);
    }
}
