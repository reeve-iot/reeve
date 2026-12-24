using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.NativePlugins;

internal sealed partial class LandlockCheck(NativePluginSettings settings, NativeStarter starter, ILogger logger)
{
    private const int ScopesVersion = 6;

    private int asked;

    public async Task WarnOnceAsync()
    {
        if (Interlocked.Exchange(ref asked, 1) == 1)
        {
            return;
        }

        using var process = starter.Start(new ProcessStartInfo(settings.Launcher, ["--landlock"]) { RedirectStandardOutput = true });
        var version = int.Parse(await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (version == 0)
        {
            LogNoLandlock(logger);
        }
        else if (version < ScopesVersion)
        {
            LogNoScopes(logger, version);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The kernel of this machine has no Landlock, so native plugins of this pool can read each other's files and the pool's, its environment and its token included. Update the kernel or turn Landlock on.")]
    private static partial void LogNoLandlock(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The kernel of this machine has version {Version} of Landlock, which keeps native plugins of this pool from each other's files but not from sending signals to the pool and to each other or from connecting to their abstract sockets. Update the kernel to 6.12 or later.")]
    private static partial void LogNoScopes(ILogger logger, int version);
}
