using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core.Network;
using Reeve.Workloads.Manifest;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Reeve.Infrastructure.Workloads;

using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.Tests.Workloads.Preview;

public sealed class ReservedParameterLockstepGuardTests
{
    public static TheoryData<string, WorkloadProviderId> Corpus()
    {
        var data = new TheoryData<string, WorkloadProviderId>();
        foreach (var name in CorpusManifests.Keys)
        {
            data.Add(name, KubernetesProvider.Id);
            data.Add(name, DockerProvider.Id);
            data.Add(name, ManualProvider.Id);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void The_projector_and_resolver_reserved_parameter_sites_agree(string corpusMember, WorkloadProviderId provider)
    {
        var workload = CorpusManifests[corpusMember];

        var descriptors = ReservedParameterDescriptorProjector.Project(workload, ShippedWorkloadProviders.Describe(provider));
        var descriptorNames = descriptors.Select(d => d.Name).ToList();

        descriptorNames.Should().OnlyHaveUniqueItems("a reserved name is projected exactly once");

        var declaredNames = workload.Parameters
            .Where(p => !string.IsNullOrEmpty(p.Name))
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var resolverSet = ResolverReservedNames(workload, provider, declaredNames);
        var expectedResolverSet = descriptors
            .Where(d => d.ProviderApplicable && !declaredNames.Contains(d.Name))
            .Select(d => d.Name)
            .ToList();

        resolverSet.Should().BeEquivalentTo(expectedResolverSet,
            "the resolver (the only producer of a reserved VALUE) must equal the provider-applicable descriptors the "
            + $"author did not re-declare [{corpusMember} on {provider}]");
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void The_two_network_names_are_at_both_sites_or_at_none(string corpusMember, WorkloadProviderId provider)
    {
        var workload = CorpusManifests[corpusMember];
        var expected = workload.Network is { } net && (net.HostNetwork || net.Attachments.Count > 0);

        var descriptorNames = ReservedParameterDescriptorProjector.Project(workload, ShippedWorkloadProviders.Describe(provider))
            .Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var declaredNames = workload.Parameters
            .Where(p => !string.IsNullOrEmpty(p.Name)).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var resolvedKeys = WorkloadParameterResolver
            .Resolve(workload, EmptyOperatorValues, ShippedWorkloadProviders.Describe(provider)).Keys.ToHashSet(StringComparer.Ordinal);

        foreach (var name in new[] { "network.mode", "network.attachments" })
        {
            descriptorNames.Contains(name).Should().Be(expected, $"site 3 [{corpusMember} on {provider}]");
            resolvedKeys.Contains(name).Should().Be(expected, $"site 2 [{corpusMember} on {provider}]");
        }
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void The_user_namespace_switch_follows_the_provider_trait(string corpusMember, WorkloadProviderId provider)
    {
        const string name = WorkloadParameterResolver.UserNamespaceParameterName;
        var workload = CorpusManifests[corpusMember];
        var descriptor = ShippedWorkloadProviders.Describe(provider);
        var declared = workload.Parameters.Any(p => p.Name == name);

        var projected = ReservedParameterDescriptorProjector.Project(workload, descriptor).Single(d => d.Name == name);
        projected.Renderable.Should().Be(descriptor.Offers(WorkloadFeature.UserNamespace));
        projected.ProviderApplicable.Should().Be(descriptor.Offers(WorkloadFeature.UserNamespace));
        var resolvedKeys = WorkloadParameterResolver.Resolve(workload, EmptyOperatorValues, descriptor).Keys;
        resolvedKeys.Contains(name).Should().Be(descriptor.Offers(WorkloadFeature.UserNamespace) || declared,
            $"site 2 [{corpusMember} on {provider}]");
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void The_apparmor_profile_follows_the_provider_trait(string corpusMember, WorkloadProviderId provider)
    {
        const string name = WorkloadParameterResolver.AppArmorProfileParameterName;
        var workload = CorpusManifests[corpusMember];
        var descriptor = ShippedWorkloadProviders.Describe(provider);

        var projected = ReservedParameterDescriptorProjector.Project(workload, descriptor).Single(d => d.Name == name);
        projected.Renderable.Should().Be(descriptor.Offers(WorkloadFeature.AppArmor));
        projected.ProviderApplicable.Should().Be(descriptor.Offers(WorkloadFeature.AppArmor));
        WorkloadParameterResolver.Resolve(workload, EmptyOperatorValues, descriptor).Keys.Contains(name)
            .Should().Be(descriptor.Offers(WorkloadFeature.AppArmor), $"site 2 [{corpusMember} on {provider}]");
    }

    [Fact]
    public void The_corpus_actually_exercises_every_divergence_class_at_once()
    {
        var workload = CorpusManifests["hostDbus+ports+volumes+slot"];

        var onDocker = ReservedParameterDescriptorProjector.Project(workload, DockerProvider.Descriptor);
        var onKubernetes = ReservedParameterDescriptorProjector.Project(workload, KubernetesProvider.Descriptor);

        onDocker.Should().ContainSingle(d => d.Name == "port.api.hostPort").Which.ProviderApplicable.Should().BeTrue();
        onKubernetes.Should().ContainSingle(d => d.Name == "port.api.hostPort").Which.ProviderApplicable.Should().BeFalse();

        onDocker.Should().Contain(d => d.Name == "volumeSize.data");

        onDocker.Should().Contain(d => d.Name == "dbusHostPath");

        CorpusManifests["author-redeclares-reserved-names"].Parameters
            .Select(p => p.Name).Should().Contain(["network.mode", "dbusHostPath"]);

        var slotted = ReservedParameterDescriptorProjector.Project(
            CorpusManifests["device-slot-multi-group-auto"], KubernetesProvider.Descriptor);
        slotted.Select(d => d.Name).Should().Contain(["acc[0]", "acc[2]", "acc[0]:gid", "stick[1]"]);
        slotted.Select(d => d.Name).Should().NotContain("stick[0]:gid", "group:none contributes no gid key");
        slotted.Select(d => d.Name).Should().NotContain("acc", "a single declared key is never reserved");
    }

    private static readonly IReadOnlyDictionary<string, string?> EmptyOperatorValues =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    private static ISet<string> ResolverReservedNames(
        WorkloadManifest workload, WorkloadProviderId provider, ISet<string> declaredNames)
        => WorkloadParameterResolver.Resolve(workload, EmptyOperatorValues, ShippedWorkloadProviders.Describe(provider))
            .Keys
            .Where(k => !declaredNames.Contains(k))
            .ToHashSet(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, WorkloadManifest> CorpusManifests =
        new Dictionary<string, WorkloadManifest>(StringComparer.Ordinal)
        {
            ["plain"] = Manifest(),

            ["userNamespace-hint-redeclared"] = Manifest(parameters:
                [new WorkloadParameter { Name = "security.userNamespace", Type = WorkloadParameterType.Boolean, Hint = "author hint" }]),

            ["hostNetwork-only"] = Manifest(network: new WorkloadNetwork { HostNetwork = true }),

            ["slot-only"] = Manifest(
                network: new WorkloadNetwork
                {
                    Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "lan" }],
                },
                parameters: [Param("lan", WorkloadParameterType.NetworkAttachment)]),

            ["hostDbus+ports+volumes+slot"] = Manifest(
                privileges: new WorkloadPrivileges { HostDbus = true },
                network: new WorkloadNetwork
                {
                    Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "lan" }],
                    Ports =
                    [
                        new WorkloadPort { Name = "api", Port = 8080, Protocol = "tcp" },
                        new WorkloadPort { Name = "metrics", Port = 9090, Protocol = "tcp" },
                    ],
                },
                parameters: [Param("lan", WorkloadParameterType.NetworkAttachment)],
                volumes: [Volume("data"), Volume("cache")]),

            ["ports-only"] = Manifest(
                network: new WorkloadNetwork
                {
                    Ports = [new WorkloadPort { Name = "api", Port = 8080, Protocol = "tcp" }],
                }),

            ["volumes-only"] = Manifest(volumes: [Volume("data")]),

            ["author-redeclares-reserved-names"] = Manifest(
                privileges: new WorkloadPrivileges { HostDbus = true },
                network: new WorkloadNetwork
                {
                    Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "lan" }],
                },
                parameters:
                [
                    Param("lan", WorkloadParameterType.NetworkAttachment),
                    Param("network.mode", WorkloadParameterType.Enum, @default: "cluster"),
                    Param("dbusHostPath", WorkloadParameterType.Text, @default: "/var/run/dbus"),
                ]),

            ["device-slot-multi"] = Manifest(
                privileges: new WorkloadPrivileges
                {
                    Devices = [new WorkloadDevice { Parameter = "acc", MaxCount = 4 }],
                },
                parameters: [Param("acc", WorkloadParameterType.DevicePath)]),

            ["device-slot-single-group-auto"] = Manifest(
                privileges: new WorkloadPrivileges
                {
                    Devices =
                    [
                        new WorkloadDevice
                        {
                            Parameter = "acc",
                            MaxCount = 1,
                            Group = WorkloadDeviceGroup.Auto,
                        },
                    ],
                },
                parameters: [Param("acc", WorkloadParameterType.DevicePath)]),

            ["device-slot-multi-group-auto"] = Manifest(
                privileges: new WorkloadPrivileges
                {
                    Devices =
                    [
                        new WorkloadDevice
                        {
                            Parameter = "acc",
                            MaxCount = 3,
                            DeviceKind = WorkloadDeviceKind.GpuRender,
                            Group = WorkloadDeviceGroup.Auto,
                        },
                        new WorkloadDevice { Parameter = "stick", MaxCount = 2 },
                    ],
                },
                parameters:
                [
                    Param("acc", WorkloadParameterType.DevicePath),
                    Param("stick", WorkloadParameterType.DevicePath),
                ]),
        };

    private static WorkloadParameter Param(string name, WorkloadParameterType type, string? @default = null) => new()
    {
        Name = name,
        Type = type,
        Default = @default,
    };

    private static WorkloadVolume Volume(string id) => new()
    {
        Id = id,
        MountPath = $"/{id}",
        Size = "1Gi",
        Criticality = VolumeCriticality.Recoverable,
    };

    private static WorkloadManifest Manifest(
        WorkloadPrivileges? privileges = null,
        WorkloadNetwork? network = null,
        IReadOnlyList<WorkloadParameter>? parameters = null,
        IReadOnlyList<WorkloadVolume>? volumes = null) => new()
    {
        Id = "wl",
        DisplayName = "Lockstep corpus",
        Image = new WorkloadImage { Ref = "registry.example/x", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.Service,
        Privileges = privileges,
        Network = network,
        Parameters = parameters ?? [],
        Volumes = volumes ?? [],
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };
}
