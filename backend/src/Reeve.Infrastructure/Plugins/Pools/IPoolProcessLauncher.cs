namespace Reeve.Infrastructure.Plugins.Pools;

internal interface IPoolProcessLauncher
{
    IPoolProcess Launch(PoolLaunchRequest request, Action<string> onOutputLine);
}
