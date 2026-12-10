namespace Reeve.Infrastructure.Plugins;

public sealed record UnmetSdkFloor(Reeve.PluginPackaging.SemVer Floor, Reeve.PluginPackaging.SemVer Provided)
{
    public string? Message => Reeve.PluginPackaging.SdkCompatibility.Judge(Provided, Floor).Message;
}
