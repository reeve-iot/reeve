#pragma warning disable RWMACHINE001
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunSchedule(
    IWorkflowRunAlarms alarms, TimeProvider clock, TimeSpan retryInterval, TimeSpan reminderPeriod) : IMachineWakeScheduler
{
    public const string BackstopReminder = "backstop";

    public const string WakeReminder = "wake";

    public static readonly TimeSpan LongestTimer = TimeSpan.FromDays(1);

    public static readonly TimeSpan LongestReminder = TimeSpan.FromDays(30);

    private bool? backstopArmed;
    private bool? wakeReminderArmed;

    public async ValueTask SetBackstopAsync(bool armed, CancellationToken cancellationToken)
    {
        if (backstopArmed == armed)
        {
            return;
        }

        if (armed)
        {
            await alarms.RegisterReminderAsync(BackstopReminder, reminderPeriod, reminderPeriod).ConfigureAwait(false);
        }
        else
        {
            await alarms.UnregisterReminderAsync(BackstopReminder).ConfigureAwait(false);
        }

        backstopArmed = armed;
    }

    public async ValueTask SetWakeAsync(MachineWake? wake, CancellationToken cancellationToken)
    {
        switch (wake)
        {
            case null:
                alarms.ClearTimer();
                await DisarmWakeReminderAsync().ConfigureAwait(false);
                break;
            case { Durable: true }:
                await alarms.RegisterReminderAsync(WakeReminder, DueIn(wake.At, LongestReminder), reminderPeriod).ConfigureAwait(false);
                wakeReminderArmed = true;
                alarms.ClearTimer();
                break;
            default:
                alarms.SetTimer(DueIn(wake.At, LongestTimer), retryInterval);
                await DisarmWakeReminderAsync().ConfigureAwait(false);
                break;
        }
    }

    private async Task DisarmWakeReminderAsync()
    {
        if (wakeReminderArmed == false)
        {
            return;
        }

        await alarms.UnregisterReminderAsync(WakeReminder).ConfigureAwait(false);
        wakeReminderArmed = false;
    }

    private TimeSpan DueIn(DateTimeOffset at, TimeSpan longest)
    {
        var due = at - clock.GetUtcNow();
        return due <= TimeSpan.Zero ? TimeSpan.Zero : due < longest ? due : longest;
    }
}
