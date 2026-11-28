using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.ManagedState;

public interface IWorkloadManagedStateReader
{
    Task<WorkloadManagedState?> ReadAsync(CancellationToken cancellationToken);

    IDisposable ServeUnservedAsDefaults();
}

public sealed class WorkloadManagedStateReader(
    IConfiguration configuration,
    IAppliedSnapshotDeclarations declarations,
    IAppliedSnapshotStatusReader statusReader,
    IManagedWorkloadSettings managedSettings,
    IWorkloadProviderSwitchGate switchGate) : IWorkloadManagedStateReader
{
    private const string TokenField = "Token";
    private const string KubeconfigField = "Kubeconfig";

    public async Task<WorkloadManagedState?> ReadAsync(CancellationToken cancellationToken)
    {
        var providersManaged = managedSettings.ProvidersManaged;
        var orchestratorManaged = managedSettings.OrchestratorManaged;
        if (!providersManaged && !orchestratorManaged) return null;

        var heads = await statusReader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var declared = declarations.Current();
        WorkloadOrchestratorSettings settings;
        using (managedSettings.ServeUnservedAsDefaults())
        {
            settings = await managedSettings.ServedAsync(cancellationToken).ConfigureAwait(false);
        }

        var pending = await switchGate.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new WorkloadManagedState
        {
            Providers = providersManaged ? FeatureState(FeatureKeys.WorkloadProviders, declared, heads) : null,
            Orchestrator = orchestratorManaged ? FeatureState(FeatureKeys.WorkloadOrchestrator, declared, heads) : null,
            ConfiguredProviders = providersManaged && managedSettings.NotServedReason(FeatureKeys.WorkloadProviders) is not null
                ? null
                : settings.ConfiguredProviders?.Select(provider => provider.Value).Order(StringComparer.Ordinal).ToArray(),
            SwitchPending = pending is null ? null : new WorkloadProviderSwitchPendingState
            {
                DeclaredTarget = pending.DeclaredTarget,
                ActiveProvider = pending.ActiveProvider,
                Code = pending.Code,
                Reason = pending.Reason,
                SinceUtc = pending.SinceUtc,
            },
            Secrets = providersManaged ? DeclaredSecrets() : [],
        };
    }

    public IDisposable ServeUnservedAsDefaults() => managedSettings.ServeUnservedAsDefaults();

    private WorkloadManagedFeatureState FeatureState(
        string feature, IReadOnlyList<DeclaredSnapshotStatus> declared, IReadOnlyList<AppliedSnapshotFeatureStatus> heads)
    {
        var status = declared.FirstOrDefault(item => string.Equals(item.Feature, feature, StringComparison.Ordinal));
        var head = heads.FirstOrDefault(item => string.Equals(item.Feature, feature, StringComparison.Ordinal));
        var error = status?.Error ?? (status is { UnresolvedReferences.Count: > 0 }
            ? "Cannot resolve " + string.Join(", ", status.UnresolvedReferences.Select(item => $"{item.Field} ({item.Reference})"))
            : null);
        return new WorkloadManagedFeatureState
        {
            Feature = feature,
            DeclaredSha = status?.Sha,
            DeclarationError = error,
            Active = head?.Active is { } active
                ? new WorkloadManagedActiveVersion { Version = active.Version, Sha = active.Sha, ActivatedAtUtc = active.ActivatedAtUtc }
                : null,
            Pending = head is { PendingCode: { } code, PendingReason: { } reason, PendingSinceUtc: { } since }
                ? new WorkloadManagedPending { Code = code, Reason = reason, SinceUtc = since }
                : null,
            NotServedReason = managedSettings.NotServedReason(feature),
        };
    }

    private IReadOnlyList<WorkloadManagedSecret> DeclaredSecrets()
    {
        var section = configuration.GetSection(ManagedSections.PathOf(WorkloadManagedSections.Providers));
        var secrets = new List<WorkloadManagedSecret>();
        var credentials = section.GetSection("Docker:RegistryCredentials").GetChildren()
            .OrderBy(entry => int.TryParse(entry.Key, out var index) ? index : int.MaxValue)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal);
        foreach (var entry in credentials)
        {
            if (SecretOf($"Docker:RegistryCredentials:{entry.Key}:{TokenField}", entry, TokenField) is { } token) secrets.Add(token);
        }

        if (SecretOf($"Kubernetes:{KubeconfigField}", section.GetSection("Kubernetes"), KubeconfigField) is { } kubeconfig) secrets.Add(kubeconfig);
        return secrets;
    }

    private static WorkloadManagedSecret? SecretOf(string field, IConfigurationSection owner, string name)
    {
        if (!string.IsNullOrEmpty(owner[name + "_REF"]))
            return Secret(field, WorkloadManagedSecret.FormReference, owner[name + "_REF"]);
        if (!string.IsNullOrEmpty(owner[name + "_FILE"]))
            return Secret(field, WorkloadManagedSecret.FormFile, owner[name + "_FILE"]);
        return string.IsNullOrEmpty(owner[name]) ? null : Secret(field, WorkloadManagedSecret.FormInline, null);
    }

    private static WorkloadManagedSecret Secret(string field, string form, string? reference) => new()
    {
        Feature = FeatureKeys.WorkloadProviders,
        Field = field,
        Form = form,
        Reference = reference,
    };
}
