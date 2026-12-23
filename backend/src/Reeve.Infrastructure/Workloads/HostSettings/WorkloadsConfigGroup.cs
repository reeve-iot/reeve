using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed record WorkloadSettingsSnapshot(WorkloadOrchestratorSettings Library, GatewaySettingsRow Gateway);

public sealed record StoredWorkloadSettings(string? Providers, string? Selection, string? ConfiguredProviders, bool Paused);

public static class WorkloadsConfigGroup
{
    public static IServiceCollection AddWorkloadsConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<StoredWorkloadSettings, WorkloadSettingsSnapshot>(
            ConfigGroup.Workloads,
            (read, ct) => LoadAsync(read.Db, ct),
            sp =>
            {
                var protection = sp.GetRequiredService<WorkloadSecretProtection>();
                var managed = sp.GetRequiredService<IManagedWorkloadSettings>();
                return (stored, _) => Build(stored, protection, managed);
            })
        .AddConfigReaction<WorkloadSettingsSnapshot>(sp =>
        {
            var changes = sp.GetRequiredService<IWorkloadOrchestratorSettingsChanges>();
            return (_, ct) => changes.ChangedAsync(ct);
        });

    internal static async Task<StoredWorkloadSettings> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var documents = await db.WorkloadSettings.AsNoTracking()
            .ToDictionaryAsync(row => row.Feature, row => row.Document, cancellationToken).ConfigureAwait(false);
        var paused = await db.RuntimeSettings.AsNoTracking()
            .Where(row => row.Category == WorkloadSettingsStore.RuntimeCategory && row.Key == WorkloadSettingsStore.PausedKey)
            .Select(row => row.Value)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new StoredWorkloadSettings(
            documents.GetValueOrDefault(WorkloadSettingsFeatures.Providers),
            documents.GetValueOrDefault(WorkloadSettingsFeatures.Selection),
            documents.GetValueOrDefault(WorkloadSettingsFeatures.ConfiguredProviders),
            paused == "true");
    }

    internal static WorkloadOrchestratorSettings? Document(
        StoredWorkloadSettings stored, WorkloadSecretProtection protection, IManagedWorkloadSettings managed)
    {
        if (stored is { Providers: null, Selection: null, ConfiguredProviders: null })
        {
            return null;
        }

        var rows = new WorkloadSettingsRows(
            stored.Providers ?? "{}", stored.Selection ?? "{}", managed.ProvidersManaged ? stored.ConfiguredProviders : null);
        return protection.Unprotect(rows.ToDocument(stored.Paused));
    }

    internal static WorkloadSettingsSnapshot Build(
        StoredWorkloadSettings stored, WorkloadSecretProtection protection, IManagedWorkloadSettings managed) =>
        Document(stored, protection, managed) is { } document
            ? new WorkloadSettingsSnapshot(GatewayUrlsInDocument.Strip(document), GatewayUrlsInDocument.Read(document))
            : new WorkloadSettingsSnapshot(WorkloadSettingsDefaults.Initial(), GatewaySettingsRow.Empty);
}
