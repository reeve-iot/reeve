using AwesomeAssertions;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core.Network;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class NotOfferedWorkloadSurfaceTests
{
    private const string Replicas = WorkloadParameterResolver.ReplicasParameterName;

    [Fact]
    public void A_service_workload_on_kubernetes_is_offered_no_replica_count()
    {
        var workload = Manifest(WorkloadKind.Service);

        ReservedParameterDescriptorProjector.Project(workload, KubernetesProvider.Descriptor)
            .Should().Contain(d => d.Name == Replicas && d.Renderable);

        var offered = NotOfferedWorkloadSurface.ProjectReservedParameters(workload, KubernetesProvider.Descriptor);

        offered.Select(d => d.Name).Should().NotContain(Replicas);
        offered.Select(d => d.Name).Should().Contain(WorkloadParameterResolver.NodeSelectorParameterName);
    }

    [Fact]
    public void The_provider_catalog_reports_every_feature_but_the_replica_count()
    {
        IReadOnlyList<WorkloadProviderInfo> providers = [Info(KubernetesProvider.Descriptor), Info(DockerProvider.Descriptor)];

        var shown = NotOfferedWorkloadSurface.WithoutNotOfferedFeatures(providers);

        shown.Should().HaveSameCount(providers);
        foreach (var info in shown)
        {
            info.Features.Keys.Should().NotContain(WorkloadFeatures.Wire(WorkloadFeature.Replicas));
            info.Features.Should().ContainKey(WorkloadFeatures.Wire(WorkloadFeature.HttpHealth));
        }
    }

    [Theory]
    [InlineData("1")]
    [InlineData("3")]
    public void An_operator_replica_count_is_refused(string value)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [Replicas] = value };

        NotOfferedWorkloadSurface.RefusalFor(values).Should().Contain(Replicas);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_blank_replica_count_is_not_a_value(string? value)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [Replicas] = value, ["other"] = "x" };

        NotOfferedWorkloadSurface.RefusalFor(values).Should().BeNull();
    }

    [Fact]
    public void A_manifest_that_declares_the_replica_count_is_refused()
    {
        var declaring = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads =
            [
                Manifest(WorkloadKind.Service, [new WorkloadParameter { Name = Replicas, Type = WorkloadParameterType.Integer, Default = "2" }]),
            ],
        };
        var plain = new DeploymentManifest { SchemaVersion = 1, Workloads = [Manifest(WorkloadKind.Service)] };

        NotOfferedWorkloadSurface.RefusalFor(declaring).Should().Contain(Replicas);
        NotOfferedWorkloadSurface.RefusalFor(plain).Should().BeNull();
        NotOfferedWorkloadSurface.RefusalFor((DeploymentManifest?)null).Should().BeNull();
    }

    private static WorkloadProviderInfo Info(WorkloadProviderDescriptor descriptor) => new()
    {
        Provider = descriptor.Id,
        CompiledIn = true,
        Features = WorkloadFeatures.All.ToDictionary(WorkloadFeatures.Wire, descriptor.SupportOf, StringComparer.Ordinal),
    };

    private static WorkloadManifest Manifest(WorkloadKind kind, IReadOnlyList<WorkloadParameter>? parameters = null) => new()
    {
        Id = "wl",
        DisplayName = "Surface",
        Image = new WorkloadImage { Ref = "registry.example/x", Digest = "sha256:" + new string('a', 64) },
        Kind = kind,
        Parameters = parameters ?? [],
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };
}
