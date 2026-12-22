namespace Reeve.Infrastructure.Plugins;

internal static class PluginInstallLocks
{
    internal static readonly TimeSpan InstallLockPollInterval = TimeSpan.FromMilliseconds(250);
}
