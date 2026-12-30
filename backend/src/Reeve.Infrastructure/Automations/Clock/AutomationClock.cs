using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.Household.Reconciling;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed partial class AutomationClock(
    IClockTriggerReader reader,
    ITriggerMarks marks,
    IAutomationFires fires,
    ClockAlerts alerts,
    HomeConfigProvider home,
    TimeProvider time,
    ILogger<AutomationClock> logger)
{
    public static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan PauseWithoutHome = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    public async Task<ClockTick> TickAsync(ClockTick last, CancellationToken cancellationToken)
    {
        if (home.Current is not { } settings)
        {
            return last with { Pause = PauseWithoutHome };
        }

        var clock = ClockOf(settings);
        var holds = last.IsCurrent && !PagesOf(last.Triggers, time.GetUtcNow(), clock).Any(entry => entry.Page.MovesMark);
        var (triggers, isCurrent) = holds ? (last.Triggers, true) : await ReadAsync(last.Triggers, cancellationToken);
        var now = time.GetUtcNow();
        var pages = PagesOf(triggers, now, clock);
        await Task.WhenAll(pages.Select(entry => HandleAsync(entry.Trigger, entry.Page, now, clock.Zone, cancellationToken)));
        if (isCurrent && !holds)
        {
            isCurrent = await ReconcileFaultsAsync(triggers, cancellationToken);
        }

        return new ClockTick(triggers, isCurrent, PauseUntil(pages.Min(entry => entry.Page.Next)));
    }

    private static List<(ClockTrigger Trigger, SchedulePage Page)> PagesOf(
        IReadOnlyList<ClockTrigger> triggers, DateTimeOffset now, HomeClock clock) =>
        [.. triggers.Select(trigger => (trigger, PageOf(trigger, now, clock)))];

    private async Task<(IReadOnlyList<ClockTrigger> Triggers, bool IsCurrent)> ReadAsync(
        IReadOnlyList<ClockTrigger> lastRead, CancellationToken cancellationToken)
    {
        try
        {
            return (await reader.ReadEnabledAsync(cancellationToken), true);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotRead(logger, exception);
            return (lastRead, false);
        }
    }

    private HomeClock ClockOf(HomeConfig settings)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(settings.TimeZoneId, out var zone))
        {
            return new HomeClock(zone, settings.Latitude, settings.Longitude);
        }

        LogUnknownZone(logger, settings.TimeZoneId);
        return new HomeClock(TimeZoneInfo.Utc, settings.Latitude, settings.Longitude);
    }

    private static SchedulePage PageOf(ClockTrigger trigger, DateTimeOffset now, HomeClock clock)
    {
        if (!ClockSchedule.IsScheduled(trigger.TriggerTypeId) || TriggerFaults.Of(trigger.TriggerTypeId, trigger.ConfigurationJson) is not null)
        {
            return SchedulePage.Empty;
        }

        var schedule = ClockSchedule.Parse(trigger.TriggerTypeId, TriggerConfiguration.Parse(trigger.ConfigurationJson));
        var start = ScheduleBook.StartPoint(trigger.Mark, trigger.CreatedAtUtc, trigger.AutomationUpdatedAtUtc);
        return ScheduleBook.Open(schedule, start, now, clock);
    }

    private async Task HandleAsync(
        ClockTrigger trigger, SchedulePage page, DateTimeOffset now, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        try
        {
            if (page.WaitsForLocation)
            {
                await marks.TryAdvanceAsync(trigger.Id, now, cancellationToken);
            }

            if (page.Due is { } due && await marks.TryAdvanceAsync(trigger.Id, due, cancellationToken)
                && !await TryStartAsync(trigger, due, cancellationToken))
            {
                await alerts.RaiseMissedAsync(trigger, due, zone, cancellationToken);
            }

            if (page.Missed is { } missed && await marks.TryAdvanceAsync(trigger.Id, now, cancellationToken))
            {
                await alerts.RaiseMissedAsync(trigger, missed, zone, cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotHandled(logger, trigger.Id, trigger.AutomationId, exception);
        }
    }

    private async Task<bool> TryStartAsync(ClockTrigger trigger, DateTimeOffset due, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(StartLimit, time);
        using var limitOrStop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        try
        {
            await fires.FireAsync(
                new AutomationFire(
                    trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, due,
                    Payload: null, FiringDeviceId: null, Interval: null),
                limitOrStop.Token);
            return true;
        }
        catch (Exception exception)
        {
            LogStartFailed(logger, trigger.AutomationId, trigger.Id, exception);
            return false;
        }
    }

    private async Task<bool> ReconcileFaultsAsync(IReadOnlyList<ClockTrigger> triggers, CancellationToken cancellationToken)
    {
        try
        {
            return await alerts.ReconcileFaultsAsync(triggers, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogFaultsNotReconciled(logger, exception);
            return false;
        }
    }

    private TimeSpan PauseUntil(DateTimeOffset? next)
    {
        var pause = next - time.GetUtcNow() ?? LongestPause;
        return pause > LongestPause ? LongestPause : pause > TimeSpan.Zero ? pause : TimeSpan.Zero;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The schedules of the automations could not be read. The clock goes on with those it knows and reads again within a minute.")]
    private static partial void LogNotRead(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The home's time zone '{TimeZoneId}' is not known on this machine, so schedules follow UTC. Correct it in the home settings.")]
    private static partial void LogUnknownZone(ILogger logger, string timeZoneId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The schedule {TriggerId} of automation {AutomationId} could not be handled; the clock tries again within a minute.")]
    private static partial void LogNotHandled(ILogger logger, Guid triggerId, Guid automationId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Automation {AutomationId} did not run for its schedule {TriggerId}: its start failed.")]
    private static partial void LogStartFailed(ILogger logger, Guid automationId, Guid triggerId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alerts about triggers that can never fire could not be updated; the clock tries again within a minute.")]
    private static partial void LogFaultsNotReconciled(ILogger logger, Exception exception);
}

internal sealed record ClockTick(IReadOnlyList<ClockTrigger> Triggers, bool IsCurrent, TimeSpan Pause)
{
    public static ClockTick NotRead { get; } = new([], IsCurrent: false, TimeSpan.Zero);
}
