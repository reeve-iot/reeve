using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Providers.Docker;

namespace Reeve.PluginDev;

internal static class DeploySpecBuilder
{
    internal const string PlaceholderGatewayUrl = "wss://reeve.example.local/workloads/gw";

    internal const string DefaultPluginTypeId = "com.example.plugin";

    private static readonly WorkloadResourceNamerRegistry Namers = new([DockerResourceNamer.Instance]);

    internal static WorkloadDesiredSpec Build(
        WorkloadManifest workload,
        IReadOnlyList<WorkloadManifest> allWorkloads,
        WorkloadProviderId provider,
        string gatewayUrl,
        string pluginTypeId,
        IReadOnlyDictionary<string, string?> operatorValues,
        string trustedCaCertificates = "")
    {
        var settings = new WorkloadOrchestratorSettings();

        var instanceId = DeterministicGuid($"{pluginTypeId}/{workload.Id}");
        var pluginInstanceId = DeterministicGuid(pluginTypeId);
        var inst8 = WorkloadInstance.ComputeInst8(instanceId);
        var namer = Namers.For(provider);

        var siblingHosts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sibling in allWorkloads)
        {
            if (string.IsNullOrEmpty(sibling.Id))
            {
                continue;
            }

            siblingHosts[sibling.Id] = namer.ObjectName(new WorkloadNamingSubject { GroupId = pluginTypeId, WorkloadId = sibling.Id, Inst8 = inst8 });
        }

        var secretName = namer.SecretName(new WorkloadNamingSubject { GroupId = pluginTypeId, WorkloadId = workload.Id, Inst8 = inst8 });
        var values = new Dictionary<string, BootstrapValue>(
            Reeve.Infrastructure.Workloads.ReeveBootstrapValueProvider.WithLibraryKeys(
                Reeve.Infrastructure.Workloads.ReeveBootstrapValueProvider.Resolve(
                    new Reeve.Infrastructure.Workloads.ReeveBootstrapInputs
                    {
                        InstanceId = instanceId,
                        GatewayBaseUrl = gatewayUrl,
                        BackendBaseUrl = gatewayUrl,
                        TrustedCaCertificates = trustedCaCertificates,
                    }),
                instanceId),
            StringComparer.Ordinal);
        foreach (var (siblingId, host) in siblingHosts)
        {
            values[$"workloadHost:{siblingId}"] = BootstrapValue.Literal(host);
        }

        var bootstrap = new WorkloadBootstrapContext
        {
            InstanceId = instanceId,
            Values = values,
            SecretName = secretName,
            ProvisionedCredentials = Reeve.Infrastructure.Workloads.HostBootstrap.ReeveCredentials.Provisioned,
            HostEnv = Reeve.Infrastructure.Workloads.HostBootstrap.ReeveHostEnv.Contribute(workload),
        };

        var descriptor = Reeve.Infrastructure.Workloads.ShippedWorkloadProviders.Describe(provider);

        var resolvedParameters = WorkloadParameterResolver.Resolve(workload, operatorValues, descriptor);

        return WorkloadDesiredSpecFactory.Compute(
            workload,
            settings,
            resolvedParameters,
            bootstrap,
            descriptor,
            namer,
            pluginInstanceId,
            pluginTypeId,
            instanceId,
            installationId: "author-cli");
    }

    private static Guid DeterministicGuid(string name)
    {
        var ns = new Guid("6f3c1e0a-9b2d-4c7e-8a1f-0d5e6b7c8a90");
        var nsBytes = ns.ToByteArray();
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);

        byte[] hash;
        using (var sha1 = System.Security.Cryptography.SHA1.Create())
        {
            var combined = new byte[nsBytes.Length + nameBytes.Length];
            Buffer.BlockCopy(nsBytes, 0, combined, 0, nsBytes.Length);
            Buffer.BlockCopy(nameBytes, 0, combined, nsBytes.Length, nameBytes.Length);
            hash = sha1.ComputeHash(combined);
        }

        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes);
    }
}
