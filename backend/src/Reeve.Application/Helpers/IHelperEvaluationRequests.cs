namespace Reeve.Application.Helpers;

public interface IHelperEvaluationRequests
{
    Task<bool> RequestAsync(Guid helperId, DateTimeOffset? lateReportAtUtc = null);

    Task<bool> RequestAfterSwitchAsync(Guid helperId, Guid logicalDeviceId, DateTimeOffset? lateReportAtUtc = null);
}
