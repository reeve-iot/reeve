namespace Reeve.PluginAbstractions;

/// <summary>Secret protection pre-derived under an instance-scoped purpose the plugin CANNOT rebase; the host
/// derives <c>Reeve.Plugin.{pluginTypeId}.{instanceId:N}</c>.</summary>
public interface IPluginDataProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] protectedData);
}
