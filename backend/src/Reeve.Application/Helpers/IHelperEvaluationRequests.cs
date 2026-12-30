namespace Reeve.Application.Helpers;

public readonly record struct ChangedHelperInput(Guid DeviceOrHelperId, DateTimeOffset? LateReportAtUtc);

public interface IHelperEvaluationRequests
{
    Task<bool> RequestAsync(Guid helperId, ChangedHelperInput? input = null);

    Task<bool> RequestAfterSwitchAsync(Guid helperId, Guid logicalDeviceId, DateTimeOffset? lateReportAtUtc = null);
}
