namespace Reeve.Infrastructure.Workflows.Grains;

internal interface IWorkflowRunAlarms
{
    Task RegisterReminderAsync(string name, TimeSpan due, TimeSpan period);

    Task UnregisterReminderAsync(string name);

    void SetTimer(TimeSpan due, TimeSpan period);

    void ClearTimer();
}
