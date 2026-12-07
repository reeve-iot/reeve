using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads;

public sealed partial class WorkloadDefaultedPortsLogger : IHostedService
{
    private static readonly Dictionary<Type, string> RemediesForSingleReplicaDefaults = new()
    {
        [typeof(IWorkloadLockProvider)] = "register Reeve's own lock provider",
        [typeof(IWorkloadLeaderElection)] = "register Reeve's own leader election",
    };

    private readonly WorkloadDefaultedPortsReport report;
    private readonly ILogger<WorkloadDefaultedPortsLogger> logger;

    public WorkloadDefaultedPortsLogger(
        WorkloadDefaultedPortsReport report,
        ILogger<WorkloadDefaultedPortsLogger> logger)
    {
        this.report = report ?? throw new ArgumentNullException(nameof(report));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var port in report.OnLibraryDefaults)
        {
            LogPortDefaulted(logger, port.Name);

            var remedy = RemediesForSingleReplicaDefaults.GetValueOrDefault(port);
            if (remedy is not null)
            {
                logger.LogWarning(
                    "Workloads: {Port} is on the library's single-replica default — {Remedy}.",
                    port.Name,
                    remedy);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Workloads: {Port} is supplied by the library — Reeve registered no override for it.")]
    private static partial void LogPortDefaulted(ILogger logger, string port);
}
