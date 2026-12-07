using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed partial class WorkloadSessionDiagnosticsStore : IWorkloadSessionDiagnosticsRecorder, IWorkloadSessionDiagnosticsReader
{
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ILogger<WorkloadSessionDiagnosticsStore> logger;
    private readonly IOptions<WorkloadGatewayOptions> options;
    private readonly KnownWorkloadInstanceIds known;
    private readonly TimeProvider time;
    private long lastUnknownLogTicks;
    private int unknownSinceLastLog;

    public WorkloadSessionDiagnosticsStore(
        IServiceScopeFactory scopeFactory,
        ILogger<WorkloadSessionDiagnosticsStore> logger,
        IOptions<WorkloadGatewayOptions> options,
        KnownWorkloadInstanceIds known,
        TimeProvider time)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.known = known ?? throw new ArgumentNullException(nameof(known));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task RecordAttemptAsync(Guid instanceId, WorkloadSessionAttemptState state, string? detail, CancellationToken cancellationToken, bool tokenVerified = false)
        => UpsertBestEffortAsync(
            instanceId,
            tokenVerified,
            (row, nowUtc) => row.RecordAttempt(state, detail, nowUtc),
            $"attempt {state}",
            cancellationToken);

    public Task RecordDisconnectAsync(Guid instanceId, WorkloadSessionDisconnectCause cause, string? detail, CancellationToken cancellationToken, bool tokenVerified = false)
        => UpsertBestEffortAsync(
            instanceId,
            tokenVerified,
            (row, nowUtc) => row.RecordDisconnect(cause, detail, nowUtc),
            $"disconnect {cause}",
            cancellationToken);

    public async Task<WorkloadSessionDiagnostics?> GetAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkloadSessionDiagnostics
            .AsNoTracking()
            .SingleOrDefaultAsync(d => d.InstanceId == instanceId, cancellationToken);
    }

    public async Task<WorkloadGatewayStatusAggregate> GetGatewayStatusAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var stored = await db.WorkloadSessionDiagnostics
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var rows = await VisibleRowsAsync(stored, cancellationToken);

        return WorkloadGatewayStatusProjection.Aggregate(rows, time.GetUtcNow(), options.Value.RecentHandshakeFailureWindow);
    }

    private async Task<IReadOnlyList<WorkloadSessionDiagnostics>> VisibleRowsAsync(
        List<WorkloadSessionDiagnostics> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return rows;
        }

        try
        {
            return WorkloadGatewayStatusProjection.Visible(rows, await known.ReadAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not list workload instances; the gateway status shows every stored diagnostics row.");
            return rows;
        }
    }

    private void LogUnknownInstance(Guid instanceId)
    {
        Interlocked.Increment(ref unknownSinceLastLog);
        var now = time.GetTimestamp();
        var last = Interlocked.Read(ref lastUnknownLogTicks);
        if (last != 0 && time.GetElapsedTime(last, now) < TimeSpan.FromMinutes(1))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref lastUnknownLogTicks, now, last) != last)
        {
            return;
        }

        var unknownCount = Interlocked.Exchange(ref unknownSinceLastLog, 0);
        LogUnknownDialWithoutRow(logger, instanceId, unknownCount);
    }

    private async Task UpsertBestEffortAsync(
        Guid instanceId,
        bool tokenVerified,
        Action<WorkloadSessionDiagnostics, DateTimeOffset> mutate,
        string what,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!tokenVerified && !await known.IsKnownAsync(instanceId, cancellationToken))
            {
                LogUnknownInstance(instanceId);
                return;
            }

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var nowUtc = time.GetUtcNow();
            var row = await db.WorkloadSessionDiagnostics
                .SingleOrDefaultAsync(d => d.InstanceId == instanceId, cancellationToken);
            if (row is null)
            {
                row = WorkloadSessionDiagnostics.Create(instanceId, nowUtc);
                db.WorkloadSessionDiagnostics.Add(row);
            }

            mutate(row, nowUtc);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            LogDiagnosticsRecordFailed(logger, ex, what, instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Gateway dial for instance {InstanceId}, which is neither a workload instance nor the Matter bridge, left no diagnostics row ({Count} since the last report).")]
    private static partial void LogUnknownDialWithoutRow(ILogger logger, Guid instanceId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to record workload session diagnostics ({What}) for instance {InstanceId} (non-fatal).")]
    private static partial void LogDiagnosticsRecordFailed(ILogger logger, Exception exception, string what, Guid instanceId);
}
