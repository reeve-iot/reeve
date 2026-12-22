using System.Globalization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Operations;

public sealed class PluginOperationRunningException(PluginOperation? running)
    : PluginInstallFailedException(InstallInProgressReason, Describe(running))
{
    private static string Describe(PluginOperation? running) =>
        running is null
            ? "Another operation of this plugin has just ended. Try again."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"An {Name(running.Kind)} of this plugin is running (started at {running.StartedUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC). Wait until it ends.");

    private static string Name(PluginOperationKind kind) => kind switch
    {
        PluginOperationKind.Install => "install",
        PluginOperationKind.Update => "update",
        _ => "uninstall",
    };
}

public sealed class PluginOperationEndedException(Exception? innerException = null)
    : PluginInstallFailedException(
        OperationEndedReason,
        "This operation of the plugin was closed before it was finished. Start it again.",
        innerException)
{
    public const string OperationEndedReason = "operation_ended";
}
