using System.Linq.Expressions;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal static class RemovedDeviceStop
{
    public static readonly Expression<Func<Automation, bool>> Rule = automation =>
        automation.DisabledReason == AutomationDisabledReasons.DeviceRemoved
        || (automation.IsEnabled && automation.Holds.Any(hold => hold.Reason == AutomationDisabledReasons.DeviceRemoved));
}
