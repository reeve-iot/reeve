using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Workloads.Domain;

namespace Reeve.Infrastructure.Plugins;

public enum WorkloadApprovalGateResult
{
    Allowed = 0,

    MissingApprovePermission = 1,

    MissingAcknowledgement = 2,
}

internal static class WorkloadDeploymentConsent
{
    internal static bool ShouldRecordConsentedProfile(
        bool hasDeployment,
        bool interceptForWorkloadUpdate,
        bool isAutoUpdate,
        bool deploymentRequiresApproval,
        PluginGrant grantForConsent)
        => hasDeployment
            && !interceptForWorkloadUpdate
            && !(isAutoUpdate && deploymentRequiresApproval)
            && Reeve.Domain.Entities.DeploymentGrantPrecedence.PermitsDeployment(grantForConsent);

    internal static bool ShouldInterceptForWorkloadUpdate(
        string? currentInstalledVersion, bool isUpdate, string candidateVersion, bool hasDeployment, int workloadInstanceCount)
        => isUpdate
            && hasDeployment
            && workloadInstanceCount > 0
            && !string.Equals(currentInstalledVersion, candidateVersion, StringComparison.Ordinal);

    internal static (string? PreviousVersion, bool IsUpdate) ResolveUpdateBaseline(
        IEnumerable<Reeve.Domain.Entities.PluginInstallation> installations, string pluginTypeId)
    {
        var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(installations, pluginTypeId);
        return (installation?.InstalledVersion, installation is not null);
    }

    internal static string? EvaluateDeploymentFeasibilityRefusal(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? previous,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? candidate,
        string? installedVersion,
        string candidateVersion)
    {
        if (previous is null || candidate is null)
        {
            return null;
        }

        var diff = Reeve.Workloads.Abstractions.Domain.WorkloadDeploymentDiff.Compute(
            previous,
            ProfilesFromManifest(previous),
            NoResolvedParameters,
            candidate,
            ProfilesFromManifest(candidate));

        var facts = Reeve.Infrastructure.Workloads.Update.DeploymentPermitFacts.FromDiff(diff);
        var contributor = new Reeve.Infrastructure.Workloads.Update.ProtocolDeploymentPermitContributor();
        var decision = Reeve.Infrastructure.Workloads.Update.DeploymentPermitEvaluator.EvaluateWith(contributor, facts, candidate);

        return contributor.DescribeRefusal(decision, facts, installedVersion, candidateVersion);
    }

    private static Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> ProfilesFromManifest(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest manifest)
        => manifest.Workloads.ToDictionary(
            w => w.Id,
            w => Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements.FromWorkload(w, EmptyResolvedParameterValues),
            StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> EmptyResolvedParameterValues =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> NoResolvedParameters =
        new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> StagedAttachmentNames(
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> staged,
        IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames)
    {
        var names = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (workloadId, requirements) in staged)
        {
            if (requirements.NetworkMode != Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkMode.OperatorNetwork)
            {
                names[workloadId] = [];
            }
            else if (attachmentNames.GetValueOrDefault(workloadId) is { Count: > 0 } consented)
            {
                names[workloadId] = consented;
            }
        }

        return names;
    }

    internal static async Task<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?> LoadInstalledDeploymentAsync(
        PluginInstallation installation, Reeve.Infrastructure.Workloads.IPluginReleaseManifests releases,
        ILogger logger, CancellationToken cancellationToken)
    {
        var repositoryId = installation.RepositoryId;
        var installedVersion = installation.InstalledVersion;
        var manifestJson = installation.ArtifactManifestJson;
        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            manifestJson = await releases.ReadManifestJsonAsync(repositoryId, installedVersion, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            return null;
        }

        try
        {
            return PluginReleaseManifest.ParseManifest(manifestJson, logger).Deployment;
        }
        catch (Exception ex)
        {
            PluginUpdateSnapshots.LogInstalledReleaseManifestUnreadable(logger, ex, installedVersion, repositoryId);
            return null;
        }
    }

    internal static Reeve.Domain.Workloads.ConsentedDeploymentProfile DeriveConsentedDeploymentProfile(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        var operatorValues = operatorParameters ?? WorkloadDeploymentParameters.EmptyDeploymentParameters;
        return DeriveConsentedDeploymentProfile(deployment, _ => operatorValues, provider);
    }

    internal static Reeve.Domain.Workloads.ConsentedDeploymentProfile DeriveEffectiveConsentedDeploymentProfile(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> effectiveParametersByWorkload,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
        => DeriveConsentedDeploymentProfile(
            deployment,
            workloadId => effectiveParametersByWorkload.GetValueOrDefault(workloadId) ?? WorkloadDeploymentParameters.EmptyDeploymentParameters,
            provider);

    private static Reeve.Domain.Workloads.ConsentedDeploymentProfile DeriveConsentedDeploymentProfile(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        Func<string, IReadOnlyDictionary<string, string?>> parametersFor,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        var profiles = new Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>(StringComparer.Ordinal);
        var attachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var workload in deployment.Workloads)
        {
            var resolved = Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.Resolve(workload, parametersFor(workload.Id), provider);
            var resolvedForProfile = resolved
                .Where(kvp => kvp.Value is not null)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value!, StringComparer.Ordinal);
            var requirements = Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements.FromWorkload(workload, resolvedForProfile, provider);
            profiles[workload.Id] = requirements;
            if (Reeve.Infrastructure.Workloads.Consent.ConsentedAttachmentNames.Of(workload, requirements, resolved) is { } names)
            {
                attachmentNames[workload.Id] = names;
            }
        }

        return new Reeve.Domain.Workloads.ConsentedDeploymentProfile(profiles) { AttachmentNames = attachmentNames };
    }

    internal static (bool RequiresApproval, Reeve.Domain.Workloads.ConsentedDeploymentProfile? Candidate) JudgeConsentCandidate(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> effectiveParametersByWorkload,
        IReadOnlyDictionary<string, string?>? requestParameters,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider,
        bool isAutoUpdate)
    {
        try
        {
            return (
                EffectiveDeploymentRequiresApproval(deployment, effectiveParametersByWorkload, provider),
                deployment is null ? null : DeriveEffectiveConsentedDeploymentProfile(deployment, effectiveParametersByWorkload, provider));
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException) when (isAutoUpdate)
        {
            return (
                DeploymentRequiresApproval(deployment, requestParameters, provider),
                deployment is null ? null : DeriveConsentedDeploymentProfile(deployment, requestParameters, provider));
        }
    }

    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NoAttachmentNames =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    internal static Reeve.Workloads.Abstractions.Network.NetworkAttachmentObservation ToAttachmentObservation(
        string name,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkAttachmentDto> byName)
        => new()
        {
            Name = name,
            Exists = byName.ContainsKey(name),
        };

    internal static bool DeploymentRequiresApproval(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment)
    {
        if (deployment is null)
        {
            return false;
        }

        foreach (var workload in deployment.Workloads)
        {
            if (Reeve.Infrastructure.Workloads.Consent.WorkloadConsentGate.RequiresApproval(workload))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool DeploymentRequiresApproval(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        var operatorValues = operatorParameters ?? WorkloadDeploymentParameters.EmptyDeploymentParameters;
        return DeploymentRequiresApproval(deployment, _ => operatorValues, provider);
    }

    internal static bool EffectiveDeploymentRequiresApproval(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> effectiveParametersByWorkload,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
        => DeploymentRequiresApproval(
            deployment,
            workloadId => effectiveParametersByWorkload.GetValueOrDefault(workloadId) ?? WorkloadDeploymentParameters.EmptyDeploymentParameters,
            provider);

    private static bool DeploymentRequiresApproval(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        Func<string, IReadOnlyDictionary<string, string?>> parametersFor,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        if (deployment is null)
        {
            return false;
        }

        foreach (var workload in deployment.Workloads)
        {
            var resolved = Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.Resolve(
                workload, parametersFor(workload.Id), provider);

            if (Reeve.Infrastructure.Workloads.Consent.WorkloadConsentGate.RequiresApproval(workload, resolved))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool DeclaresComponentImage(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment)
    {
        if (deployment is null)
        {
            return false;
        }

        foreach (var workload in deployment.Workloads)
        {
            if (!string.IsNullOrEmpty(workload.Image?.Component))
            {
                return true;
            }
        }

        return false;
    }

    internal static WorkloadApprovalGateResult EvaluateWorkloadApprovalGate(
        bool deploymentRequiresApproval, bool callerHoldsApprove, bool consentAcknowledged, bool isAutoUpdate = false,
        bool consentCoveredByPriorInstall = false)
    {
        if (!deploymentRequiresApproval)
        {
            return WorkloadApprovalGateResult.Allowed;
        }

        if (isAutoUpdate)
        {
            return WorkloadApprovalGateResult.Allowed;
        }

        if (!callerHoldsApprove)
        {
            return WorkloadApprovalGateResult.MissingApprovePermission;
        }

        if (!consentAcknowledged && !consentCoveredByPriorInstall)
        {
            return WorkloadApprovalGateResult.MissingAcknowledgement;
        }

        return WorkloadApprovalGateResult.Allowed;
    }

    internal static bool ConsentCoveredByPriorInstall(
        Reeve.Domain.Workloads.ConsentedDeploymentProfile? recorded,
        Reeve.Domain.Workloads.ConsentedDeploymentProfile candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (recorded is null)
        {
            return false;
        }

        foreach (var (workloadId, desired) in candidate.Workloads)
        {
            if (!recorded.Workloads.TryGetValue(workloadId, out var consented))
            {
                return false;
            }

            if (!consented.Covers(desired, out _))
            {
                return false;
            }

            if (desired.NetworkMode == Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkMode.OperatorNetwork
                && !AttachmentNamesConsented(recorded, candidate, workloadId))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AttachmentNamesConsented(
        Reeve.Domain.Workloads.ConsentedDeploymentProfile recorded,
        Reeve.Domain.Workloads.ConsentedDeploymentProfile candidate,
        string workloadId)
        => recorded.AttachmentNames.GetValueOrDefault(workloadId) is { } consented
            && consented.SequenceEqual(candidate.AttachmentNames.GetValueOrDefault(workloadId) ?? [], StringComparer.Ordinal);
}
