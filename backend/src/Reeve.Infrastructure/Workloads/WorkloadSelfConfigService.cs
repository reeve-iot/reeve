using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Reeve.Workloads.Abstractions.Providers;

using Reeve.Workloads.Domain;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadSelfConfigService(
    IWorkloadInstanceRepository repository,
    IWorkloadReconcileInputsProvider inputsProvider,
    Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
    ILogger<WorkloadSelfConfigService> logger) : IWorkloadSelfConfigService
{
    private readonly IWorkloadInstanceRepository repository = repository;
    private readonly IWorkloadReconcileInputsProvider inputsProvider = inputsProvider;

    public async Task<WorkloadSelfConfigResult> GetSelfAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var instance = await repository.GetByIdAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null || instance.State == WorkloadInstanceState.Terminating)
        {
            return WorkloadSelfConfigResult.NotFound();
        }

        var read = await inputsProvider.GetInputsAsync(instance, cancellationToken).ConfigureAwait(false);
        if (read.Refusal is { } refusal)
        {
            logger.LogWarning(
                "Self-config for workload {InstanceId} denied: the host refused its bootstrap ({Reason}).",
                instance.Id, refusal);
            return WorkloadSelfConfigResult.NotConsented();
        }

        if (read.Inputs is not { } inputs
            || !await Reeve.Infrastructure.Workloads.Consent.DeploymentConsentReads
                .ConsentsToBackendRestAsync(consentStore, instance, cancellationToken).ConfigureAwait(false))
        {
            return WorkloadSelfConfigResult.NotConsented();
        }

        var parameters = MaskResolvedParameters(instance.GetResolvedParameters(), inputs.WorkloadManifest);
        var siblingHosts = await ResolveSiblingWorkloadHostsAsync(instance, cancellationToken).ConfigureAwait(false);

        return WorkloadSelfConfigResult.Success(new WorkloadSelfResponse
        {
            InstanceId = instance.Id,
            ModuleId = instance.GroupId,
            WorkloadId = instance.WorkloadId,
            SpecHash = instance.DesiredSpecHash,
            AppVersion = inputs.InstalledGroupVersion,
            GatewayUrl = ReeveBootstrapValueProvider.LiteralOf(inputs.Bootstrap.Values, "backendBaseUrl"),
            BackendBaseUrl = ReeveBootstrapValueProvider.LiteralOf(inputs.Bootstrap.Values, "backendBaseUrl"),
            Parameters = parameters,
            SiblingWorkloadHosts = siblingHosts,
        });
    }

    private static IReadOnlyDictionary<string, string?> MaskResolvedParameters(
        IReadOnlyDictionary<string, string?> resolved, WorkloadManifest? workload)
        => WorkloadParameterMaskPolicy.Mask(resolved, WorkloadParameterMaskPolicy.UnmaskedNames(workload));

    private async Task<IReadOnlyDictionary<string, string>> ResolveSiblingWorkloadHostsAsync(
        WorkloadInstance self, CancellationToken cancellationToken)
    {
        var siblings = await repository
            .ListByPluginInstanceAsync(self.GroupInstanceId, cancellationToken)
            .ConfigureAwait(false);

        var hosts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sibling in siblings)
        {
            if (sibling.Id == self.Id || string.Equals(sibling.WorkloadId, self.WorkloadId, StringComparison.Ordinal))
            {
                continue;
            }

            hosts[sibling.WorkloadId] = DefaultWorkloadResourceNamer.Instance.ObjectName(
                new WorkloadNamingSubject { GroupId = sibling.GroupId, WorkloadId = sibling.WorkloadId, Inst8 = sibling.Inst8 });
        }

        return hosts;
    }
}
