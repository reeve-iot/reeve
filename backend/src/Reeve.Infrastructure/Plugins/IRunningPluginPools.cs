namespace Reeve.Infrastructure.Plugins;

internal interface IRunningPluginPools
{
    IReadOnlyDictionary<Guid, string> RunningPools();
}
