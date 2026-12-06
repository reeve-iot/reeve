using Reeve.PluginAbstractions.Views;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class ViewTargets
{
    public const string Build = "plugin.view.build";
}

public sealed record ViewBuildRequest(Guid InstanceId, string ViewId);

public sealed record ViewAnswer(PluginViewContent? Content);
