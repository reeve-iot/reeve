namespace Reeve.PluginHost.Loading;

internal interface IPluginBuilds
{
    Task<IPluginBuild> EnsureAsync(string pluginTypeId, string? filesDigest, CancellationToken cancellationToken, string? home = null);
}
