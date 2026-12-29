using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Startup;

public sealed partial class SchemaCheck(
    IServiceScopeFactory scopes, LiveBackends backends, TimeProvider time, ILogger<SchemaCheck> logger)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan Patience = SiloHeartbeatWatch.MayStillWrite + (2 * Interval);

    public async Task EnsureMayMigrateAsync(CancellationToken cancellationToken = default)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            switch (await DecideAsync(cancellationToken).ConfigureAwait(false))
            {
                case SchemaDecision.NewerDatabase newer:
                    throw new StartRefusedException(
                        $"The database is newer than this build, which does not know the migrations {string.Join(", ", newer.Ids)}. "
                        + "Start the build that applied them or a later one, or restore the backup taken before the upgrade.");
                case SchemaDecision.OthersAlive alive:
                    var names = string.Join(", ", alive.Others.Select(other => $"'{other.ReplicaId}' ({other.Build})"));
                    if (time.GetElapsedTime(started) >= Patience)
                    {
                        throw new StartRefusedException(
                            $"This build has to migrate the database while other replicas are still running: {names}. "
                            + "Take the full stop: stop every replica, then start this build.");
                    }

                    LogWaiting(logger, names);
                    await Task.Delay(Interval, time, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    return;
            }
        }
    }

    private async Task<SchemaDecision> DecideAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        DbContext[] contexts =
        [
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            scope.ServiceProvider.GetRequiredService<WorkflowDbContext>(),
            scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>(),
        ];
        var schemas = new List<SchemaMigrations>();
        foreach (var context in contexts)
        {
            var applied = await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
            schemas.Add(new SchemaMigrations([.. context.Database.GetMigrations()], [.. applied]));
        }

        var others = await backends.ReadOthersAsync(cancellationToken).ConfigureAwait(false);
        return SchemaDecision.Decide(schemas, others);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "This build has to migrate the database and waits for the replicas that are still running to stop: {Others}.")]
    private static partial void LogWaiting(ILogger logger, string others);
}
