using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public interface IWorkloadOrchestratorSettingsWriter
{
    Task<WorkloadOrchestratorSettingsResponse> UpdateAsync(
        WorkloadOrchestratorSettings settings, CancellationToken cancellationToken = default);

    Task SaveProviderEntryAsync(WorkloadProviderId provider, JsonElement entry, CancellationToken cancellationToken = default);

    Task SaveSelectionAsync(WorkloadOrchestratorConfig selection, CancellationToken cancellationToken = default);

    Task SetReconciliationPausedAsync(bool paused, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<bool> SeedIfNeverSavedAsync(WorkloadOrchestratorSettings settings, CancellationToken cancellationToken = default);
}

public sealed class WorkloadOrchestratorSettingsWriter(
    WorkloadSettingsWriteScope writeScope,
    IWorkloadSettingsStore store,
    IWorkloadOrchestratorSettingsRules rules,
    ICompiledProviderCatalog providerCatalog,
    IWorkloadOrchestratorSettingsJudge judge,
    IWorkloadOrchestratorSettingsService settingsService,
    IWorkloadSettingsRefresh refresh,
    IWorkloadOrchestratorSettingsChanges changes,
    IManagedWorkloadSettings managed,
    IOwnershipCoordinationMode coordinationMode,
    ILogger<WorkloadOrchestratorSettingsWriter> logger,
    IDeploymentCapabilities capabilities) : IWorkloadOrchestratorSettingsWriter
{
    public async Task<WorkloadOrchestratorSettingsResponse> UpdateAsync(
        WorkloadOrchestratorSettings settings, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(stored => WorkloadSettingsSubmission.Prepare(rules, settings, stored), judged: true, cancellationToken)
            .ConfigureAwait(false);
        return await settingsService.GetAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task SaveProviderEntryAsync(WorkloadProviderId provider, JsonElement entry, CancellationToken cancellationToken = default)
    {
        if (!providerCatalog.IsCompiledIn(provider))
        {
            throw new WorkloadOrchestratorSettingsValidationException($"The provider '{provider}' is not compiled into this build; only a compiled-in provider has settings.");
        }

        return ApplyAsync(stored => WorkloadSettingsChange.ReplaceProviderEntry(rules, stored, provider, entry), judged: true, cancellationToken);
    }

    public Task SaveSelectionAsync(WorkloadOrchestratorConfig selection, CancellationToken cancellationToken = default) =>
        ApplyAsync(stored => WorkloadSettingsChange.ReplaceSelection(rules, stored, selection), judged: true, cancellationToken);

    public async Task SetReconciliationPausedAsync(bool paused, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.WorkloadOperations, caller, "Pausing or resuming workload reconciliation is refused.");
        await ApplyAsync(stored => WorkloadSettingsChange.SetPaused(stored, paused), judged: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyAsync(
        Func<WorkloadOrchestratorSettings, WorkloadOrchestratorSettings> change, bool judged, CancellationToken cancellationToken)
    {
        try
        {
            await using var write = await writeScope.BeginAsync(cancellationToken).ConfigureAwait(false);
            var stored = await store.LoadAsync(cancellationToken).ConfigureAwait(false) ?? new WorkloadOrchestratorSettings();
            var proposed = change(stored);
            if (judged)
            {
                await refresh.RefreshAsync(cancellationToken).ConfigureAwait(false);
                var judgedDocument = AnyManaged
                    ? ManagedWorkloadWrites.Judged(proposed, await managed.ServedAsync(cancellationToken).ConfigureAwait(false), managed)
                    : proposed;
                WorkloadSettingsRefusal.ThrowIfRefused(
                    await judge.JudgeAsync(judgedDocument, HostFacts(), cancellationToken).ConfigureAwait(false),
                    managed.ProvidersManaged ? judgedDocument.ConfiguredProviders : null);
            }

            await store.SaveAsync(proposed, ManagedWorkloadWrites.Writable(managed), cancellationToken).ConfigureAwait(false);
            await write.CommitAsync(appendChangeEntry: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await PublishAsync().ConfigureAwait(false);
        }
    }

    private bool AnyManaged =>
        managed.ProvidersManaged || managed.OrchestratorManaged
        || managed.HeldBySnapshot(FeatureKeys.WorkloadProviders) || managed.HeldBySnapshot(FeatureKeys.WorkloadOrchestrator);

    private WorkloadSettingsHostFacts HostFacts() => WorkloadHostFactsFactory.For(coordinationMode.IsClustered);

    public async Task<bool> SeedIfNeverSavedAsync(
        WorkloadOrchestratorSettings settings, CancellationToken cancellationToken = default)
    {
        bool seeded;
        await using (var write = await writeScope.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            var stored = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            seeded = stored is null || GatewayUrlsInDocument.HoldsOnlyUrls(stored);
            if (seeded)
            {
                var urls = stored is null ? GatewaySettingsRow.Empty : GatewayUrlsInDocument.Read(stored);
                await store.SaveAsync(GatewayUrlsInDocument.With(settings, urls), ManagedWorkloadWrites.Writable(managed), cancellationToken)
                    .ConfigureAwait(false);
            }

            await write.CommitAsync(appendChangeEntry: seeded, cancellationToken).ConfigureAwait(false);
        }

        if (seeded)
        {
            await PublishAsync().ConfigureAwait(false);
        }

        return seeded;
    }

    private Task PublishAsync() => WorkloadSettingsChangePublisher.PublishAsync(
        async token =>
        {
            await refresh.RefreshAsync(token).ConfigureAwait(false);
            await changes.ChangedAsync(token).ConfigureAwait(false);
        },
        logger,
        "Publishing the workload settings change failed; the next refresh or change entry brings every replica current.",
        TimeProvider.System);
}
