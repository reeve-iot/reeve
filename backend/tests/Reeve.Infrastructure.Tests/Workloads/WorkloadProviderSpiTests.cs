using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core.Providers;
using Reeve.Workloads.Testing;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

using Reeve.Workloads.Domain;
namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadProviderSpiTests
{
    [Fact]
    public async Task ApplyAsync_rejects_an_adopted_claim_whose_retained_pvc_is_absent_when_the_hook_is_armed()
    {
        var provider = new InMemoryWorkloadProvider(KubernetesProvider.Descriptor) { FailAbsentAdoptedClaims = true };
        var spec = SpecWithAdoptedClaim("reeve-wl-zwave-zwave-js-bindkeys-gone1234");

        var result = await provider.ApplyAsync(spec, progress: null);

        result.Succeeded.Should().BeFalse();
        result.Reason.Should().Be(WorkloadApplyReason.Rejected, "an absent adopted claim is a fail-closed restore refusal, not unreachable");
        provider.IsTracked(spec.InstanceId).Should().BeFalse("a rejected restore records nothing");
    }

    [Fact]
    public async Task ApplyAsync_accepts_an_adopted_claim_registered_present()
    {
        const string present = "reeve-wl-zwave-zwave-js-bindkeys-abcd1234";
        var provider = new InMemoryWorkloadProvider(KubernetesProvider.Descriptor) { FailAbsentAdoptedClaims = true };
        provider.PresentAdoptedClaimNames.Add(present);
        var spec = SpecWithAdoptedClaim(present);

        var result = await provider.ApplyAsync(spec, progress: null);

        result.Succeeded.Should().BeTrue("a present adopted claim adopts the real retained PVC");
        provider.IsTracked(spec.InstanceId).Should().BeTrue();
    }

    private static WorkloadDesiredSpec SpecWithAdoptedClaim(string resourceName)
    {
        var spec = SpecFor(withCriticalVolume: true);
        var adopted = spec.Volumes.Select(v => new ResolvedVolume
        {
            Id = v.Id,
            MountPath = v.MountPath,
            Size = v.Size,
            Criticality = v.Criticality,
            ResourceName = resourceName,
            ExistingClaim = true,
        }).ToList();
        return spec with { Volumes = adopted };
    }

    [Fact]
    public void Registry_resolves_a_registered_provider_by_kind()
    {
        var fake = new InMemoryWorkloadProvider(KubernetesProvider.Descriptor);
        var registry = new WorkloadProviderRegistry(new IWorkloadProvider[] { fake });

        registry.TryResolve(KubernetesProvider.Id).Should().BeSameAs(fake);
        registry.Resolve(KubernetesProvider.Id).Should().BeSameAs(fake);
        registry.RegisteredProviders.Should().Contain(KubernetesProvider.Id);
    }

    [Fact]
    public void Registry_TryResolve_returns_null_when_the_kind_is_not_registered()
    {
        var registry = new WorkloadProviderRegistry(Enumerable.Empty<IWorkloadProvider>());

        registry.TryResolve(KubernetesProvider.Id).Should().BeNull();
        registry.TryResolve(ManualProvider.Id).Should().BeNull();
        registry.RegisteredProviders.Should().BeEmpty();
    }

    [Fact]
    public void Registry_Resolve_throws_a_named_exception_when_unregistered()
    {
        var registry = new WorkloadProviderRegistry(Enumerable.Empty<IWorkloadProvider>());

        var act = () => registry.Resolve(ManualProvider.Id);

        act.Should().Throw<WorkloadProviderNotRegisteredException>()
            .Which.Provider.Should().Be(ManualProvider.Id);
    }

    [Fact]
    public void Registry_indexes_only_the_kinds_present_leaving_others_unresolvable()
    {
        var fake = new InMemoryWorkloadProvider(KubernetesProvider.Descriptor);
        var registry = new WorkloadProviderRegistry(new IWorkloadProvider[] { fake });

        registry.TryResolve(KubernetesProvider.Id).Should().NotBeNull();
        registry.TryResolve(DockerProvider.Id).Should().BeNull();
    }

    [Fact]
    public void WorkloadRef_from_instance_and_from_spec_agree_on_identity()
    {
        var instanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(
            id: instanceId,
            pluginInstanceId: Guid.NewGuid(),
            pluginTypeId: "zwave",
            workloadId: "zwave-js",
            createdAtUtc: DateTimeOffset.UtcNow);
        instance.SetProvider(KubernetesProvider.Id, DateTimeOffset.UtcNow);

        var spec = SpecFor(instanceId: instanceId, pluginTypeId: "zwave", workloadId: "zwave-js");

        var fromInstance = WorkloadRef.FromInstance(instance);
        var fromSpec = WorkloadRef.FromDesiredSpec(spec);

        fromInstance.Should().Be(fromSpec);
        fromInstance.InstanceId.Should().Be(instanceId);
        fromInstance.GroupId.Should().Be("zwave");
        fromInstance.WorkloadId.Should().Be("zwave-js");
        fromInstance.Inst8.Should().Be(WorkloadInstance.ComputeInst8(instanceId));
        fromInstance.Provider.Should().Be(KubernetesProvider.Id);
    }

    [Fact]
    public void WorkloadRef_exposes_the_label_selector_from_its_naming()
    {
        var instanceId = Guid.NewGuid();
        var reference = WorkloadRef.FromDesiredSpec(SpecFor(instanceId: instanceId));

        reference.InstanceSelectorLabels.Should().ContainKey(WorkloadResourceLabels.InstanceLabelKey);
        reference.InstanceSelectorLabels[WorkloadResourceLabels.InstanceLabelKey]
            .Should().Be(instanceId.ToString("D"));
    }

    [Fact]
    public void WorkloadRef_from_instance_without_a_provider_throws()
    {
        var instance = WorkloadInstance.Create(
            id: Guid.NewGuid(),
            pluginInstanceId: Guid.NewGuid(),
            pluginTypeId: "zwave",
            workloadId: "zwave-js",
            createdAtUtc: DateTimeOffset.UtcNow);

        var act = () => WorkloadRef.FromInstance(instance);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task ApplyAsync_is_thread_safe_under_concurrent_calls()
    {
        var provider = new InMemoryWorkloadProvider(KubernetesProvider.Descriptor);
        var instanceId = Guid.NewGuid();

        var applies = Enumerable.Range(0, 50)
            .Select(i => Task.Run(() => provider.ApplyAsync(SpecFor(instanceId: instanceId, hash: $"h{i}"), progress: null)));
        await Task.WhenAll(applies);

        provider.ApplyCountFor(instanceId).Should().Be(50);
        provider.IsTracked(instanceId).Should().BeTrue();
    }

    private static WorkloadDesiredSpec SpecFor(
        Guid? instanceId = null,
        string pluginTypeId = "zwave",
        string workloadId = "zwave-js",
        string hash = "spec-hash",
        bool withCriticalVolume = false)
    {
        var id = instanceId ?? Guid.NewGuid();
        var inst8 = WorkloadInstance.ComputeInst8(id);
        var volumes = withCriticalVolume
            ? new List<ResolvedVolume>
            {
                new()
                {
                    Id = "bindkeys",
                    MountPath = "/data",
                    Size = "64Mi",
                    Criticality = VolumeCriticality.Critical,
                    ResourceName = DefaultWorkloadResourceNamer.Instance.VolumeName(new WorkloadNamingSubject { GroupId = pluginTypeId, WorkloadId = workloadId, Inst8 = inst8 }, "bindkeys"),
                },
            }
            : new List<ResolvedVolume>();

        return new WorkloadDesiredSpec
        {
            GroupInstanceId = Guid.NewGuid(),
            GroupId = pluginTypeId,
            WorkloadId = workloadId,
            InstanceId = id,
            Inst8 = inst8,
            Provider = KubernetesProvider.Id,
            ResourceName = DefaultWorkloadResourceNamer.Instance.ObjectName(new WorkloadNamingSubject { GroupId = pluginTypeId, WorkloadId = workloadId, Inst8 = inst8 }),
            SecretName = DefaultWorkloadResourceNamer.Instance.SecretName(new WorkloadNamingSubject { GroupId = pluginTypeId, WorkloadId = workloadId, Inst8 = inst8 }),
            Labels = DefaultWorkloadResourceNamer.Instance.Labels(new WorkloadLabelSubject { InstanceId = id, InstallationId = "install-1", SpecHash = hash }),
            Image = "registry.example/zwave-js@sha256:" + new string('a', 64),
            Kind = WorkloadKind.SingleNode,
            Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
            Volumes = volumes,
            SpecHash = hash,
        };
    }
}
