using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed class WorkloadProvidersBehaviour(
    ManagedWorkloadJudgement judgement,
    ManagedWorkloadActivationEffects effects,
    ManagedWorkloadSettingsSource source,
    IServiceProvider services) : IAppliedSnapshotBehaviour<DeclaredWorkloadProviders>
{
    public Task<AppliedSnapshotVerdict> JudgeAsync(DeclaredWorkloadProviders candidate, CancellationToken cancellationToken) =>
        judgement.JudgeProvidersAsync(candidate, cancellationToken);

    public Task RunActivationEffectsAsync(DeclaredWorkloadProviders activated, AppliedSnapshotVersionIdentity activation, CancellationToken cancellationToken) =>
        effects.RunAsync(FeatureKeys.WorkloadProviders, () => source.Serves(FeatureKeys.WorkloadProviders, activation), cancellationToken);

    public Task ChangedAsync(DeclaredWorkloadProviders installed, CancellationToken cancellationToken) =>
        services.GetRequiredService<IWorkloadOrchestratorSettingsChanges>().ChangedAsync(cancellationToken);
}

public sealed class WorkloadOrchestratorBehaviour(
    ManagedWorkloadJudgement judgement,
    ManagedWorkloadActivationEffects effects,
    ManagedWorkloadSettingsSource source,
    IServiceProvider services) : IAppliedSnapshotBehaviour<DeclaredWorkloadOrchestrator>
{
    public Task<AppliedSnapshotVerdict> JudgeAsync(DeclaredWorkloadOrchestrator candidate, CancellationToken cancellationToken) =>
        judgement.JudgeSelectionAsync(candidate, cancellationToken);

    public Task RunActivationEffectsAsync(DeclaredWorkloadOrchestrator activated, AppliedSnapshotVersionIdentity activation, CancellationToken cancellationToken) =>
        effects.RunAsync(FeatureKeys.WorkloadOrchestrator, () => source.Serves(FeatureKeys.WorkloadOrchestrator, activation), cancellationToken);

    public Task ChangedAsync(DeclaredWorkloadOrchestrator installed, CancellationToken cancellationToken) =>
        services.GetRequiredService<IWorkloadOrchestratorSettingsChanges>().ChangedAsync(cancellationToken);
}
