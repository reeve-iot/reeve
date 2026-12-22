using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Application.Alerts;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed class AppliedSnapshotExecutor(
    IServiceScopeFactory scopeFactory,
    IEnumerable<IAppliedSnapshotExecution> executions,
    IFleetReports fleetReports,
    AppliedSnapshotSignal signal,
    TimeProvider time,
    ILoggerFactory loggers) : IOwnedJob
{
    public const string Key = "applied-snapshots";

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    public static EligibilityFilter Eligibility { get; } = EligibilityFilter.Any.Require(AppliedSnapshotCapability.Name).Forbid(SafeModeCapability.Name);

    private readonly AppliedSnapshotPass pass = new(
        executions, fleetReports, owner => (db, cancellationToken) => BeginFencedAsync(owner, db, cancellationToken),
        loggers.CreateLogger<AppliedSnapshotPass>());

    private readonly ILogger logger = loggers.CreateLogger<AppliedSnapshotExecutor>();

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await RunOnceAsync(context, stop).ConfigureAwait(false);
                await signal.WaitAsync(Interval, time, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    internal async Task RunOnceAsync(OwnedContext owner, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var store = new AppliedSnapshotStore(db, scope.ServiceProvider.GetRequiredService<IChangeLog>(), time);
            await pass.RunAsync(owner, store, cancellationToken).ConfigureAwait(false);
            var alerts = new AppliedSnapshotPendingAlerts(
                scope.ServiceProvider.GetRequiredService<IAlertRegistry>(), scope.ServiceProvider.GetRequiredService<IOpenAlertReader>(), time,
                loggers.CreateLogger<AppliedSnapshotPendingAlerts>());
            owner.EnsureOwner();
            await alerts.ReconcileAsync(await store.ReadHeadsAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("An applied snapshot pass failed ({ExceptionType}); the next pass tries again.", exception.GetType().Name);
        }
    }

    internal static async Task<IAppliedSnapshotTransaction> BeginFencedAsync(OwnedContext owner, ReeveDbContext db, CancellationToken cancellationToken) =>
        new Fenced(await owner.BeginFencedTransactionAsync(db, cancellationToken: cancellationToken).ConfigureAwait(false));

    private sealed class Fenced(FencedDbContextTransaction inner) : IAppliedSnapshotTransaction
    {
        public System.Data.Common.DbTransaction Transaction { get; } = inner.Transaction.GetDbTransaction();

        public Task CommitAsync(CancellationToken cancellationToken) => inner.CommitAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
