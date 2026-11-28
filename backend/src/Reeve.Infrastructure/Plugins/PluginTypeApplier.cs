using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

internal interface IPluginTypeApplier
{
    Task<ActivationOutcome> ApplyInstallAsync(PluginInstallEvent installEvent, RegistryCommit commit, CancellationToken cancellationToken);

    Task<bool> ReconcileOrphanedTypesAsync(
        IReadOnlyDictionary<string, DateTimeOffset> confirmedUninstalls, Func<string, bool> stillUninstalled, CancellationToken cancellationToken);
}
