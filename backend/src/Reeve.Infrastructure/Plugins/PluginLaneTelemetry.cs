using System.Diagnostics;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

public static class PluginLaneTelemetry
{
    public const string SourceName = "Reeve.Infrastructure.Plugins.InstanceLane";

    public const string ResultTag = "reeve.plugin.lane.result";

    internal static readonly ActivitySource Source = new(SourceName);

    internal static void End(Activity? activity, CallResult result)
    {
        if (activity is null)
            return;
        activity.SetTag(ResultTag, result.GetType().Name.ToLowerInvariant());
        if (result is CallResult.Failed or CallResult.FailedToStop)
            activity.SetStatus(ActivityStatusCode.Error);
        activity.Stop();
    }
}
