using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginOperationAbandonedException(string step)
    : PluginInstallFailedException(
        InstallInProgressReason,
        $"This replica stopped before {step}: it is draining or lost its cluster lock. Try again.")
{
    internal static void ThrowIfLost(string step, CancellationToken lost)
    {
        if (lost.IsCancellationRequested)
        {
            throw new PluginOperationAbandonedException(step);
        }
    }
}
