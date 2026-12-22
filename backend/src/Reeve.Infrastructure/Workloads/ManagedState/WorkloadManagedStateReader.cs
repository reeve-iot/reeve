using Microsoft.Extensions.Configuration;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.ManagedState;

public interface IWorkloadManagedStateReader
{
    Task<WorkloadManagedState?> ReadAsync(CancellationToken cancellationToken);
}

public sealed class WorkloadManagedStateReader(
    IConfiguration configuration,
    IOpenAlertReader openAlerts,
    IManagedWorkloadSettings managedSettings,
    IWorkloadOrchestratorSettingsSource settingsSource,
    IWorkloadProviderSwitchGate switchGate) : IWorkloadManagedStateReader
{
    private const string TokenField = "Token";
    private const string KubeconfigField = "Kubeconfig";

    public async Task<WorkloadManagedState?> ReadAsync(CancellationToken cancellationToken)
    {
        var providersManaged = managedSettings.ProvidersManaged;
        var orchestratorManaged = managedSettings.OrchestratorManaged;
        if (!providersManaged && !orchestratorManaged) return null;

        var declarations = await PendingDeclarations.ReadAsync(openAlerts, cancellationToken).ConfigureAwait(false);
        var settings = await settingsSource.GetAsync(cancellationToken).ConfigureAwait(false);
        var pending = await switchGate.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new WorkloadManagedState
        {
            Providers = providersManaged ? FeatureState(FeatureKeys.WorkloadProviders, declarations) : null,
            Orchestrator = orchestratorManaged ? FeatureState(FeatureKeys.WorkloadOrchestrator, declarations) : null,
            ConfiguredProviders = settings.ConfiguredProviders?.Select(provider => provider.Value).Order(StringComparer.Ordinal).ToArray(),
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

    private static WorkloadManagedFeatureState FeatureState(string feature, IReadOnlyDictionary<string, PendingDeclaration> declarations) => new()
    {
        Feature = feature,
        Pending = declarations.GetValueOrDefault(feature) is { Code: { } code, Reason: { } reason, PendingSinceUtc: { } since }
            ? new WorkloadManagedPending { Code = code, Reason = reason, SinceUtc = since }
            : null,
    };

    private List<WorkloadManagedSecret> DeclaredSecrets()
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
