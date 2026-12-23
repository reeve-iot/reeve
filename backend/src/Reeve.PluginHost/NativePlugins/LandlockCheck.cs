using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.NativePlugins;

internal sealed partial class LandlockCheck(NativePluginSettings settings, NativeStarter starter, ILogger logger)
{
    private int asked;

    public async Task WarnOnceAsync()
    {
        if (Interlocked.Exchange(ref asked, 1) == 1)
        {
            return;
        }

        using var process = starter.Start(new ProcessStartInfo(settings.Launcher, ["--landlock"]) { RedirectStandardOutput = true });
        var version = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (version.Trim() == "0")
        {
            LogNoLandlock(logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The kernel of this machine has no Landlock, so native plugins of this pool can read each other's files and the pool's. Update the kernel or turn Landlock on.")]
    private static partial void LogNoLandlock(ILogger logger);
}
