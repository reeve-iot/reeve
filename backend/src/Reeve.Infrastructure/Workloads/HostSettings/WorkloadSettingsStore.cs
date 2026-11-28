using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public interface IWorkloadSettingsStore
{
    Task<WorkloadOrchestratorSettings?> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(WorkloadOrchestratorSettings document, CancellationToken cancellationToken = default);

    Task SaveAsync(WorkloadOrchestratorSettings document, WorkloadSettingsParts parts, CancellationToken cancellationToken = default);
}

public sealed class WorkloadSettingsStore(
    ReeveDbContext db,
    IRuntimeSettingsStore runtime,
    WorkloadSecretProtection protection,
    ISystemClock clock) : IWorkloadSettingsStore
{
    internal const string RuntimeCategory = "workload-orchestrator";

    internal const string PausedKey = "reconciliation-paused";

    public async Task<WorkloadOrchestratorSettings?> LoadAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.WorkloadSettings.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var providers = rows.FirstOrDefault(row => row.Feature == WorkloadSettingsFeatures.Providers)?.Document ?? "{}";
        var selection = rows.FirstOrDefault(row => row.Feature == WorkloadSettingsFeatures.Selection)?.Document ?? "{}";
        var paused = await runtime.GetAsync<bool>(RuntimeCategory, PausedKey, cancellationToken).ConfigureAwait(false);
        return protection.Unprotect(new WorkloadSettingsRows(providers, selection).ToDocument(paused));
    }

    public Task SaveAsync(WorkloadOrchestratorSettings document, CancellationToken cancellationToken = default) =>
        SaveAsync(document, WorkloadSettingsParts.All, cancellationToken);

    public async Task SaveAsync(
        WorkloadOrchestratorSettings document, WorkloadSettingsParts parts, CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var stored = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var plain = WorkloadSettingsRows.From(document);
        var current = stored is null ? null : WorkloadSettingsRows.From(stored);
        var protectedRows = WorkloadSettingsRows.From(protection.Protect(document));
        if (parts.HasFlag(WorkloadSettingsParts.Providers) && (current is null || !current.SameProviders(plain)))
        {
            await UpsertRowAsync(WorkloadSettingsFeatures.Providers, protectedRows.ProvidersJson, now, cancellationToken).ConfigureAwait(false);
        }

        if (parts.HasFlag(WorkloadSettingsParts.Selection) && (current is null || !current.SameSelection(plain)))
        {
            await UpsertRowAsync(WorkloadSettingsFeatures.Selection, protectedRows.SelectionJson, now, cancellationToken).ConfigureAwait(false);
        }

        await runtime.SetAsync(RuntimeCategory, PausedKey, document.ReconciliationPaused, ct: cancellationToken).ConfigureAwait(false);
    }

    private async Task UpsertRowAsync(string feature, string document, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var existing = await db.WorkloadSettings.SingleOrDefaultAsync(row => row.Feature == feature, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            db.WorkloadSettings.Add(new WorkloadSettingsRow(feature, document, now));
        }
        else
        {
            existing.Replace(document, now);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
