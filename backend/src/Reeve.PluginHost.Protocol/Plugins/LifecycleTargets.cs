namespace Reeve.PluginHost.Protocol.Plugins;

public static class LifecycleTargets
{
    public const string Describe = "plugin.describe";
    public const string Create = "plugin.create";
    public const string Start = "plugin.start";
    public const string Stop = "plugin.stop";
    public const string Dispose = "plugin.dispose";
    public const string Health = "plugin.health";
    public const string Menu = "plugin.menu";
}
