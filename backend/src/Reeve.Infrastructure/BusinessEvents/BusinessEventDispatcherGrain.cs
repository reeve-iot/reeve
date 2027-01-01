using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BusinessEvents;

[Alias("reeve.events.IBusinessEventDispatcher")]
internal interface IBusinessEventDispatcher : IHomeSingletonGrain
{
    [Alias("Wake")]
    Task Wake();
}

internal sealed partial class BusinessEventDispatcherGrain(
    IApplicationClock clock,
    IApplicationScopes scopes,
    IBackendReplicas replicas,
    BusinessEventRegistry registry,
    ILogger<BusinessEventDispatcherGrain> logger) : HomeSingletonGrain(clock, logger), IBusinessEventDispatcher
{
    private readonly CancellationTokenSource deactivating = new();
    private readonly IApplicationClock applicationClock = clock;
    private readonly WorkCycle cycle = new();
    private Task run = Task.CompletedTask;
    private IGrainTimer? pause;
    private Action? replicasChanged;
    private int failedRuns;

    public Task Wake()
    {
        Ask();
        return Task.CompletedTask;
    }

    protected override void Configure()
    {
    }

    protected override Task OnStartingAsync(CancellationToken cancellationToken)
    {
        var self = this.AsReference<IBusinessEventDispatcher>();
        replicasChanged = () => self.Wake().Ignore();
        replicas.Changed += replicasChanged;
        Ask();
        return Task.CompletedTask;
    }

    protected override async Task OnStoppingAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        replicas.Changed -= replicasChanged;
        cycle.Stop();
        pause?.Dispose();
        await deactivating.CancelAsync();
        await run.WaitAsync(cancellationToken);
        deactivating.Dispose();
    }

    private void Ask()
    {
        if (cycle.Ask())
        {
            run = RunAsync(deactivating.Token);
        }
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            do
            {
                pause?.Dispose();
                pause = null;
                PauseFor(await NextPauseAsync(stopping), stopping);
            }
            while (cycle.Done());
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    private async Task<TimeSpan?> NextPauseAsync(CancellationToken stopping)
    {
        try
        {
            var earliest = await DispatchAsync(stopping);
            failedRuns = 0;
            return earliest is { } due ? TimeSpan.FromTicks(Math.Max(0, (due - applicationClock.Time.GetUtcNow()).Ticks)) : null;
        }
        catch (Exception exception) when (!stopping.IsCancellationRequested)
        {
            var retry = RetryPauses.After(failedRuns++);
            LogRunFailed(logger, exception, retry.TotalSeconds);
            return retry;
        }
    }

    private void PauseFor(TimeSpan? length, CancellationToken stopping)
    {
        if (length is not { } due || stopping.IsCancellationRequested)
        {
            return;
        }

        pause = this.RegisterGrainTimer(
            _ =>
            {
                Ask();
                return Task.CompletedTask;
            },
            new GrainTimerCreationOptions(due, Timeout.InfiniteTimeSpan) { Interleave = true });
    }

    private async Task<DateTimeOffset?> DispatchAsync(CancellationToken stopping)
    {
        await using var scope = scopes.Open();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var stuck = scope.ServiceProvider.GetRequiredService<StuckEventAlerts>();
        var waiting = await db.Set<BusinessEventRow>()
            .AsNoTracking()
            .OrderBy(row => row.RaisedAtUtc)
            .ThenBy(row => row.Id)
            .ToListAsync(stopping);
        DateTimeOffset? earliest = null;
        foreach (var row in waiting)
        {
            var next = row.NextAttemptAtUtc > applicationClock.Time.GetUtcNow()
                ? row.NextAttemptAtUtc
                : await AttemptAsync(db, stuck, row, stopping);
            if (next is not null && (earliest is null || next < earliest))
            {
                earliest = next;
            }
        }

        return earliest;
    }

    private async Task<DateTimeOffset?> AttemptAsync(
        ReeveDbContext db, StuckEventAlerts stuck, BusinessEventRow row, CancellationToken stopping)
    {
        var domains = registry.DomainsFollowing(row.Type);
        var failures = domains.Length > 0 ? await PublishAsync(row, stopping) : DeliveryFailures.None;
        if (row.Attempts < StuckEventAlerts.AfterAttempts && await FinishAsync(db, row.Id, domains, stopping))
        {
            return null;
        }

        var missing = await MissingAsync(db, row.Id, domains, stopping);
        var uncleared = await stuck.ClearRecoveredAsync(row, missing, stopping);
        if (missing.Length == 0 && uncleared.Length == 0 && await FinishAsync(db, row.Id, domains, stopping))
        {
            return null;
        }

        var next = await PostponeAsync(db, row, [.. missing, .. uncleared], stopping);
        if (next is not null)
        {
            await stuck.RaiseAsync(row, missing, failures, stopping);
        }

        return next;
    }

    private async Task<DeliveryFailures> PublishAsync(BusinessEventRow row, CancellationToken stopping)
    {
        try
        {
            await BusinessEventChannel.Writer<BusinessEventEnvelope>(ServiceProvider)
                .Publish(new BusinessEventEnvelope(row.Id, row.Type, row.Payload, BusinessEventDelivery.Stored), stopping);
            return DeliveryFailures.None;
        }
        catch (Exception exception) when (!stopping.IsCancellationRequested)
        {
            var failures = DeliveryFailures.Of(exception);
            foreach (var failure in failures.OutsideHandlers)
            {
                LogNotDelivered(logger, failure, row.Type, row.Id);
            }

            return failures;
        }
    }

    private static async Task<string[]> MissingAsync(
        ReeveDbContext db, Guid id, string[] domains, CancellationToken stopping)
    {
        var received = await db.Set<BusinessEventReceiptRow>()
            .Where(receipt => receipt.EventId == id)
            .Select(receipt => receipt.Domain)
            .ToListAsync(stopping);
        return [.. domains.Except(received)];
    }

    private static async Task<bool> FinishAsync(ReeveDbContext db, Guid id, string[] domains, CancellationToken stopping)
    {
        var receipts = db.Set<BusinessEventReceiptRow>();
        return await db.Set<BusinessEventRow>()
            .Where(row => row.Id == id
                && receipts.Count(receipt => receipt.EventId == id && domains.Contains(receipt.Domain)) == domains.Length)
            .ExecuteDeleteAsync(stopping) == 1;
    }

    private async Task<DateTimeOffset?> PostponeAsync(
        ReeveDbContext db, BusinessEventRow row, string[] failing, CancellationToken stopping)
    {
        var next = applicationClock.Time.GetUtcNow() + RetryPauses.After(row.Attempts);
        var postponed = await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE core.business_events
            SET attempts = attempts + 1,
                next_attempt_at_utc = {next},
                failing_domains = {failing}
            WHERE id = {row.Id}
            """,
            stopping);
        return postponed == 0 ? null : next;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The dispatcher of business events could not finish its run and tries again in {Seconds} s.")]
    private static partial void LogRunFailed(ILogger logger, Exception exception, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The business event {Type} {Id} did not reach all who follow it.")]
    private static partial void LogNotDelivered(ILogger logger, Exception exception, string type, Guid id);
}
