using AwesomeAssertions;
using Reeve.Infrastructure.Applications;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Applications;

public sealed class MatterBridgeApplicationTests
{
    private const string TypeId = "matter-bridge";

    public static TheoryData<string> ProviderNames => new() { "kubernetes", "docker" };

    [Theory]
    [MemberData(nameof(ProviderNames))]
    public void The_vendor_and_product_ids_of_the_application_are_what_the_container_is_given(string providerName)
    {
        var provider = providerName == "docker" ? DockerProvider.Descriptor : KubernetesProvider.Descriptor;
        var options = new ProductImageOptions();
        options.Components[TypeId] = new ProductImageEntry { Ref = "registry.example.org/reeve/matter-bridge", Tag = "1.0.0" };
        var workload = new ApplicationTypeCatalog("1.0.0").Find(TypeId)!.Deployment.Workloads.Should().ContainSingle().Subject;
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["vendorId"] = "0xFFF2", ["productId"] = "0x8005" };

        var environment = WorkloadDesiredSpecFactory.Compute(
            workload,
            new WorkloadOrchestratorSettings(),
            WorkloadParameterResolver.Resolve(workload, values, provider),
            new WorkloadBootstrapContext
            {
                InstanceId = Guid.NewGuid(),
                SecretName = "reeve-wl-matter-bridge",
            },
            provider,
            DefaultWorkloadResourceNamer.Instance,
            pluginInstanceId: Guid.Empty,
            pluginTypeId: TypeId,
            instanceId: Guid.NewGuid(),
            installationId: "test",
            productImages: options).Env;

        environment.Should().ContainSingle(env => env.Name == "MATTER_BRIDGE_VENDOR_ID").Which.Value.Should().Be("0xFFF2");
        environment.Should().ContainSingle(env => env.Name == "MATTER_BRIDGE_PRODUCT_ID").Which.Value.Should().Be("0x8005");
    }
}
