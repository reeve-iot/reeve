using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceConsentProfileDerivationTests
{
    private static WorkloadManifest Workload(
        string id,
        WorkloadKind kind = WorkloadKind.SingleNode,
        WorkloadNetwork? network = null,
        WorkloadPrivileges? privileges = null,
        IReadOnlyList<WorkloadVolume>? volumes = null,
        IReadOnlyList<WorkloadParameter>? parameters = null)
        => new()
        {
            Id = id,
            DisplayName = id,
            Image = new WorkloadImage { Ref = "reg/img", Digest = "sha256:" + new string('a', 64) },
            Kind = kind,
            Network = network,
            Privileges = privileges,
            Volumes = volumes ?? Array.Empty<WorkloadVolume>(),
            Parameters = parameters ?? Array.Empty<WorkloadParameter>(),
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
        };

    private static WorkloadParameter DevicePathParam(string name) =>
        new() { Name = name, Type = WorkloadParameterType.DevicePath };

    private static DeploymentManifest Deployment(params WorkloadManifest[] workloads)
        => new() { SchemaVersion = 1, Workloads = workloads };

    private static DeploymentManifest SlotDeployment() => Deployment(Workload(
        "camera-plane",
        network: new WorkloadNetwork
        {
            Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "camerasNetwork" }],
        },
        parameters:
        [
            new WorkloadParameter { Name = "camerasNetwork", Type = WorkloadParameterType.NetworkAttachment },
        ]));

    [Fact]
    public void An_operator_network_deploy_with_only_a_slot_filled_consents_the_slot_name()
    {
        var parameters = new Dictionary<string, string?>
        {
            ["network.mode"] = "operatorNetwork",
            ["camerasNetwork"] = "cameras-vlan",
        };

        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            SlotDeployment(), parameters, KubernetesProvider.Descriptor);

        profile.AttachmentNames["camera-plane"].Should().Equal("cameras-vlan");
    }

    [Fact]
    public void A_reserved_list_and_a_slot_are_consented_together_in_applied_order()
    {
        var parameters = new Dictionary<string, string?>
        {
            ["network.mode"] = "operatorNetwork",
            ["network.attachments"] = "lan-a",
            ["camerasNetwork"] = "cameras-vlan,lan-a",
        };

        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            SlotDeployment(), parameters, KubernetesProvider.Descriptor);

        profile.AttachmentNames["camera-plane"].Should().Equal("lan-a", "cameras-vlan");
    }

    [Fact]
    public void A_slot_filled_outside_operator_network_mode_consents_no_name()
    {
        var parameters = new Dictionary<string, string?> { ["camerasNetwork"] = "cameras-vlan" };

        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            SlotDeployment(), parameters, KubernetesProvider.Descriptor);

        profile.AttachmentNames.Should().NotContainKey("camera-plane");
    }

    [Fact]
    public void Derives_the_security_axis_and_the_param_resolved_device_path_for_a_privileged_workload()
    {
        var deployment = Deployment(Workload(
            "matter-adapter",
            network: new WorkloadNetwork { HostNetwork = true, Mdns = true, Ipv6Required = true },
            privileges: new WorkloadPrivileges
            {
                Capabilities = new[] { WorkloadCapability.SysAdmin, WorkloadCapability.NetAdmin, WorkloadCapability.NetRaw },
                RunAsRoot = true,
                TunDevice = true,
                Devices = new[] { new WorkloadDevice { Parameter = "radioDevicePath" } },
            },
            volumes: new[]
            {
                new WorkloadVolume { Id = "chip-storage", MountPath = "/var/lib/reeve-matter-adapter", Size = "256Mi", Criticality = VolumeCriticality.Critical },
            },
            parameters: new[] { DevicePathParam("radioDevicePath") }));

        var operatorParameters = new Dictionary<string, string?> { ["radioDevicePath"] = "/dev/ttyACM0" };

        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            deployment, operatorParameters, KubernetesProvider.Descriptor);

        profile.Workloads.Should().ContainKey("matter-adapter");
        var w = profile.Workloads["matter-adapter"];
        w.Kind.Should().Be(WorkloadKind.SingleNode);
        w.HostNetwork.Should().BeTrue();
        w.Mdns.Should().BeTrue();
        w.Ipv6Required.Should().BeTrue();
        w.RunAsRoot.Should().BeTrue();
        w.TunDevice.Should().BeTrue();
        w.Capabilities.Should().Contain(new[] { "SYS_ADMIN", "NET_ADMIN", "NET_RAW" });
        w.DevicePaths.Should().BeEquivalentTo(new[] { "/dev/ttyACM0" });
        w.Volumes.Should().ContainSingle(v => v.Id == "chip-storage" && v.Criticality == VolumeCriticality.Critical);
    }

    [Fact]
    public void Derives_one_entry_per_declared_workload_keyed_by_workload_id()
    {
        var deployment = Deployment(
            Workload("ble-adapter", privileges: new WorkloadPrivileges { RunAsRoot = true }),
            Workload("zwave-adapter"));

        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            deployment, operatorParameters: null, KubernetesProvider.Descriptor);

        profile.Workloads.Keys.Should().BeEquivalentTo(new[] { "ble-adapter", "zwave-adapter" });
        profile.Workloads["ble-adapter"].RunAsRoot.Should().BeTrue();
        profile.Workloads["zwave-adapter"].RunAsRoot.Should().BeFalse();
    }

    [Fact]
    public void Null_operator_parameters_yields_no_device_paths_and_never_throws()
    {
        var deployment = Deployment(Workload(
            "matter-adapter",
            privileges: new WorkloadPrivileges
            {
                Devices = new[] { new WorkloadDevice { Parameter = "radioDevicePath" } },
            },
            parameters: new[] { DevicePathParam("radioDevicePath") }));

        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            deployment, operatorParameters: null, KubernetesProvider.Descriptor);

        profile.Workloads["matter-adapter"].DevicePaths.Should().BeEmpty();
    }

    public static TheoryData<WorkloadProviderDescriptor, string?, bool> DevicePassthroughCases => new()
    {
        { KubernetesProvider.Descriptor, "/dev/ttyUSB0", true },
        { ManualProvider.Descriptor, "/dev/ttyUSB0", true },
        { DockerProvider.Descriptor, "/dev/ttyUSB0", false },
        { KubernetesProvider.Descriptor, null, false },
    };

    [Theory]
    [MemberData(nameof(DevicePassthroughCases))]
    public void Records_the_privileged_mode_a_provider_needs_to_open_a_bound_device(
        WorkloadProviderDescriptor provider, string? boundDevice, bool expectedPrivileged)
    {
        var deployment = Deployment(Workload(
            "zwave-adapter",
            privileges: new WorkloadPrivileges
            {
                Devices = new[] { new WorkloadDevice { Parameter = "serialDevice" } },
            },
            parameters: new[] { DevicePathParam("serialDevice") }));
        var operatorParameters = new Dictionary<string, string?> { ["serialDevice"] = boundDevice };

        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(deployment, operatorParameters, provider);

        profile.Workloads["zwave-adapter"].Privileged.Should().Be(expectedPrivileged);
    }
}
