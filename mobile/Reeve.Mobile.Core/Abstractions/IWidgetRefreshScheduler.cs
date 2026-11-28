namespace Reeve.Mobile.Core.Abstractions;

public interface IWidgetRefreshScheduler
{
    Task ScheduleAsync();

    Task CancelAsync();
}
