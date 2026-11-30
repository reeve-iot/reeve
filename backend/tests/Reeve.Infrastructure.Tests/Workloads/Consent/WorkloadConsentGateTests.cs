using AwesomeAssertions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class WorkloadConsentGateTests
{
    [Fact]
    public void Consent_that_covers_the_desired_is_Allowed()
    {
        var desired = Profile(privileged: true, capabilities: new[] { "NET_ADMIN" });
        var consented = Profile(privileged: true, capabilities: new[] { "NET_ADMIN" });

        var decision = Evaluate(desired, consented);

        decision.Kind.Should().Be(WorkloadConsentDecisionKind.Allowed);
        decision.Violations.Should().BeEmpty();
    }

    [Fact]
    public void Consent_that_is_a_strict_superset_of_the_desired_is_Allowed()
    {
        var desired = Profile(capabilities: new[] { "NET_ADMIN" });
        var consented = Profile(capabilities: new[] { "NET_ADMIN", "NET_RAW" }, hostDbus: true);

        Evaluate(desired, consented).Kind.Should().Be(WorkloadConsentDecisionKind.Allowed);
    }

    [Fact]
    public void Consent_present_but_desired_added_a_capability_is_EscalationBlocked_with_violations()
    {
        var desired = Profile(capabilities: new[] { "NET_ADMIN", "SYS_ADMIN" });
        var consented = Profile(capabilities: new[] { "NET_ADMIN" });

        var decision = Evaluate(desired, consented);

        decision.Kind.Should().Be(WorkloadConsentDecisionKind.EscalationBlocked);
        decision.Violations.Should().ContainSingle()
            .Which.Should().Contain("SYS_ADMIN");
    }

    [Fact]
    public void Consent_present_but_desired_widened_a_device_path_is_EscalationBlocked()
    {
        var desired = Profile(devicePaths: new[] { "/dev/ttyUSB0", "/dev/ttyUSB1" });
        var consented = Profile(devicePaths: new[] { "/dev/ttyUSB0" });

        var decision = Evaluate(desired, consented);

        decision.Kind.Should().Be(WorkloadConsentDecisionKind.EscalationBlocked);
        decision.Violations.Should().ContainSingle().Which.Should().Contain("/dev/ttyUSB1");
    }

    [Fact]
    public void Consent_present_but_desired_flipped_a_privilege_boolean_is_EscalationBlocked()
    {
        var desired = Profile(privileged: true);
        var consented = Profile(privileged: false);

        Evaluate(desired, consented).Kind
            .Should().Be(WorkloadConsentDecisionKind.EscalationBlocked);
    }

    [Fact]
    public void Consent_absent_for_a_never_deployed_privileged_instance_is_AwaitConsent_not_Revoke()
    {
        var desired = Profile(privileged: true);

        WorkloadConsentGate
            .Evaluate(desired, consentedForWorkload: null, neverDeployed: true, desiredIsPrivileged: true)
            .Kind.Should().Be(WorkloadConsentDecisionKind.AwaitConsent);
    }

    [Fact]
    public void Consent_absent_for_a_never_deployed_non_privileged_instance_is_AwaitConsent()
    {
        var desired = Profile(hostNetwork: true);

        WorkloadConsentGate
            .Evaluate(desired, consentedForWorkload: null, neverDeployed: true, desiredIsPrivileged: false)
            .Kind.Should().Be(WorkloadConsentDecisionKind.AwaitConsent);
    }

    [Fact]
    public void Consent_absent_for_a_deployed_privileged_workload_is_RevokePrivileged()
    {
        var desired = Profile(privileged: true);

        WorkloadConsentGate
            .Evaluate(desired, consentedForWorkload: null, neverDeployed: false, desiredIsPrivileged: true)
            .Kind.Should().Be(WorkloadConsentDecisionKind.RevokePrivileged);
    }

    [Fact]
    public void Consent_absent_for_a_deployed_non_privileged_workload_is_RevokeNonPrivileged()
    {
        var desired = Profile(hostNetwork: true, mdns: true, volumes: new[] { Vol("data") });

        WorkloadConsentGate
            .Evaluate(desired, consentedForWorkload: null, neverDeployed: false, desiredIsPrivileged: false)
            .Kind.Should().Be(WorkloadConsentDecisionKind.RevokeNonPrivileged);
    }

    [Fact]
    public void A_bare_service_workload_with_no_privilege_and_no_network_revokes_as_NonPrivileged()
    {
        var desired = Profile();

        WorkloadConsentGate
            .Evaluate(desired, consentedForWorkload: null, neverDeployed: false, desiredIsPrivileged: false)
            .Kind.Should().Be(WorkloadConsentDecisionKind.RevokeNonPrivileged);
    }

    public static IEnumerable<object[]> PrivilegeTriggers()
    {
        yield return new object[] { "privileged", Profile(privileged: true) };
        yield return new object[] { "runAsRoot", Profile(runAsRoot: true) };
        yield return new object[] { "hostDbus", Profile(hostDbus: true, dbusPaths: new[] { "/var/run/dbus" }) };
        yield return new object[] { "tunDevice", Profile(tunDevice: true) };
        yield return new object[] { "capability", Profile(capabilities: new[] { "NET_ADMIN" }) };
        yield return new object[] { "devicePath", Profile(devicePaths: new[] { "/dev/ttyUSB0" }) };
        yield return new object[] { "dbusPath", Profile(dbusPaths: new[] { "/run/dbus" }) };
        yield return new object[] { "nodeLocalState", Profile(nodeLocalState: VolumeCriticality.Critical) };
    }

    [Theory]
    [MemberData(nameof(PrivilegeTriggers))]
    public void Each_privilege_trigger_makes_the_resolved_profile_privileged(string trigger, WorkloadPrivilegeRequirements desired)
    {
        WorkloadConsentGate.IsPrivileged(desired).Should().BeTrue($"'{trigger}' is a host-privilege trigger");
        WorkloadConsentGate
            .Evaluate(desired, consentedForWorkload: null, neverDeployed: false, desiredIsPrivileged: true)
            .Kind.Should().Be(WorkloadConsentDecisionKind.RevokePrivileged, $"'{trigger}' revocation must terminate");
    }

    [Fact]
    public void Network_only_flags_are_not_privilege_triggers()
    {
        WorkloadConsentGate.IsPrivileged(Profile(hostNetwork: true, mdns: true, ipv6Required: true))
            .Should().BeFalse();
    }

    [Fact]
    public void Manifest_declaration_predicate_is_privileged_for_each_declared_trigger()
    {
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: new WorkloadPrivileges { Privileged = true })).Should().BeTrue();
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: new WorkloadPrivileges { RunAsRoot = true })).Should().BeTrue();
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: new WorkloadPrivileges { HostDbus = true })).Should().BeTrue();
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: new WorkloadPrivileges { TunDevice = true })).Should().BeTrue();
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: new WorkloadPrivileges
        {
            Capabilities = new[] { WorkloadCapability.NetAdmin },
        })).Should().BeTrue();
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: new WorkloadPrivileges
        {
            Devices = new[] { new WorkloadDevice { Parameter = "devicePath" } },
        })).Should().BeTrue();
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: new WorkloadPrivileges
        {
            NodeLocalState = new NodeLocalState { Subdir = "keys", Criticality = VolumeCriticality.Critical },
        })).Should().BeTrue();
    }

    public static TheoryData<WorkloadProviderDescriptor, WorkloadConsentDecisionKind> DeviceConsentRecordedWithoutPassthroughPrivilege => new()
    {
        { KubernetesProvider.Descriptor, WorkloadConsentDecisionKind.EscalationBlocked },
        { ManualProvider.Descriptor, WorkloadConsentDecisionKind.EscalationBlocked },
        { DockerProvider.Descriptor, WorkloadConsentDecisionKind.Allowed },
    };

    [Theory]
    [MemberData(nameof(DeviceConsentRecordedWithoutPassthroughPrivilege))]
    public void A_bound_device_consented_without_the_privileged_mode_its_provider_needs_is_held(
        WorkloadProviderDescriptor provider, WorkloadConsentDecisionKind expected)
    {
        var manifest = ManifestWith(privileges: new WorkloadPrivileges
        {
            Devices = new[] { new WorkloadDevice { Parameter = "serialDevice" } },
        });
        var bound = new Dictionary<string, string> { ["serialDevice"] = "/dev/ttyUSB0" };
        var consented = WorkloadPrivilegeRequirements.FromWorkload(manifest, bound);
        var desired = WorkloadPrivilegeRequirements.FromWorkload(manifest, bound, provider);

        var decision = WorkloadConsentGate.Evaluate(
            desired, consented, neverDeployed: false, desiredIsPrivileged: WorkloadConsentGate.IsPrivileged(manifest));

        decision.Kind.Should().Be(expected);
    }

    [Fact]
    public void Manifest_declaration_predicate_survives_a_cleared_device_parameter()
    {
        var manifest = ManifestWith(privileges: new WorkloadPrivileges
        {
            Devices = new[] { new WorkloadDevice { Parameter = "devicePath" } },
        });

        var resolvedWithClearedDevice = WorkloadPrivilegeRequirements.FromWorkload(manifest, new Dictionary<string, string>());
        WorkloadConsentGate.IsPrivileged(resolvedWithClearedDevice).Should().BeFalse(
            "the resolved-profile predicate is defeated by a cleared device param (the downgrade)");

        WorkloadConsentGate.IsPrivileged(manifest).Should().BeTrue(
            "the manifest-declaration predicate cannot be demoted by a cleared parameter");
    }

    [Fact]
    public void Manifest_declaration_predicate_is_non_privileged_for_a_network_only_workload()
    {
        WorkloadConsentGate.IsPrivileged(ManifestWith(network: new WorkloadNetwork { HostNetwork = true }))
            .Should().BeFalse();
        WorkloadConsentGate.IsPrivileged(ManifestWith(privileges: null)).Should().BeFalse();
    }

    [Fact]
    public void Null_desired_throws_rather_than_silently_allowing()
    {
        var act = () => WorkloadConsentGate.Evaluate(null!, Profile(), neverDeployed: false, desiredIsPrivileged: false);
        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(false, 1, true)]
    [InlineData(true, 1, true)]
    [InlineData(false, 0, false)]
    public void The_declaration_overload_requires_approve_for_hostNetwork_or_a_declared_attachment_slot(
        bool hostNetwork, int slots, bool expected)
    {
        var manifest = ManifestWith(network: NetworkWith(hostNetwork, slots));

        WorkloadConsentGate.RequiresApproval(manifest).Should().Be(expected);
    }

    [Fact]
    public void The_declaration_overload_still_requires_approve_for_the_pre_existing_red_list_elements()
    {
        WorkloadConsentGate.RequiresApproval(
            ManifestWith(privileges: new WorkloadPrivileges { Privileged = true })).Should().BeTrue();
        WorkloadConsentGate.RequiresApproval(ManifestWith(unsupportedPodPatch: true)).Should().BeTrue();

        WorkloadConsentGate.RequiresApproval(
            ManifestWith(network: new WorkloadNetwork { Mdns = true, Ipv6Required = true })).Should().BeFalse();
    }

    [Theory]
    [InlineData("cluster", false)]
    [InlineData("hostNetwork", false)]
    [InlineData("operatorNetwork", true)]
    public void The_resolved_overload_requires_approve_exactly_when_the_operator_selected_operatorNetwork(
        string resolvedMode, bool expected)
    {
        var manifest = ManifestWith();
        WorkloadConsentGate.RequiresApproval(manifest).Should().BeFalse(
            "the fixture's DECLARATION carries no red-list element — that is what makes this matrix discriminating");

        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["network.mode"] = resolvedMode,
        };

        WorkloadConsentGate.RequiresApproval(manifest, resolved).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("OPERATORNETWORK")]
    [InlineData("operator-network")]
    [InlineData("banana")]
    public void The_resolved_overload_never_treats_an_unrecognised_mode_value_as_operatorNetwork(string? raw)
    {
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal) { ["network.mode"] = raw };

        WorkloadConsentGate.RequiresApproval(ManifestWith(), resolved).Should().BeFalse();
    }

    [Fact]
    public void The_resolved_overload_degrades_to_the_declaration_answer_for_a_null_or_empty_map()
    {
        WorkloadConsentGate.RequiresApproval(ManifestWith(), resolvedParameters: null).Should().BeFalse();
        WorkloadConsentGate.RequiresApproval(
            ManifestWith(network: NetworkWith(hostNetwork: false, slots: 1)), resolvedParameters: null)
            .Should().BeTrue("a slot-declaring workload keeps needing approve with no operator values at all");
    }

    [Fact]
    public void The_resolved_overload_is_strictly_monotone_over_the_declaration_overload()
    {
        var manifests = ApprovalCorpusManifests();
        var parameterMaps = ApprovalCorpusParameterMaps();

        manifests.Should().Contain(m => WorkloadConsentGate.RequiresApproval(m));
        manifests.Should().Contain(m => !WorkloadConsentGate.RequiresApproval(m));

        var sawStrictAddition = false;

        foreach (var manifest in manifests)
        {
            var declaration = WorkloadConsentGate.RequiresApproval(manifest);

            foreach (var map in parameterMaps)
            {
                var resolved = WorkloadConsentGate.RequiresApproval(manifest, map);

                if (declaration)
                {
                    resolved.Should().BeTrue(
                        "the resolved overload may only ADD to the approve set — a manifest the declaration "
                        + "overload approves can never be demoted by any parameter map "
                        + $"(map: {Describe(map)}, manifest: {Describe(manifest)})");
                }

                if (!declaration && resolved)
                {
                    sawStrictAddition = true;
                }
            }
        }

        sawStrictAddition.Should().BeTrue(
            "the corpus must exercise the ADDING direction too, or monotonicity would be satisfied by an overload "
            + "that is merely the declaration predicate under a different name");
    }

    [Fact]
    public void The_resolved_overload_reads_the_grammars_own_parameter_name_and_mode_token()
    {
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
                Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        };

        WorkloadConsentGate.RequiresApproval(ManifestWith(), resolved).Should().BeTrue();
    }

    [Fact]
    public void Neither_privilege_predicate_is_extended_by_the_network_mode()
    {
        var slotDeclaring = ManifestWith(network: NetworkWith(hostNetwork: false, slots: 1));

        WorkloadConsentGate.IsPrivileged(slotDeclaring).Should().BeFalse(
            "a declared attachment slot is a workloads.approve trigger, NOT a revocation-split privilege");
        WorkloadConsentGate.RequiresApproval(slotDeclaring).Should().BeTrue();

        var operatorNetworkProfile = Profile(hostNetwork: false);
        WorkloadConsentGate.IsPrivileged(operatorNetworkProfile).Should().BeFalse(
            "nor is the resolved profile's network posture a revocation-split privilege");
    }

    [Fact]
    public void The_added_workload_diff_verdict_stays_on_the_declaration_overload()
    {
        var addedWorkload = ManifestWith();
        var candidateManifest = new DeploymentManifest { SchemaVersion = 1, Workloads = [addedWorkload] };

        var resolvedSayingOperatorNetwork = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["network.mode"] = "operatorNetwork",
        };
        WorkloadConsentGate.RequiresApproval(addedWorkload, resolvedSayingOperatorNetwork).Should().BeTrue(
            "the fixture is discriminating: the resolved overload DOES approve it");

        Reeve.Infrastructure.Workloads.Update.DeploymentPermitEvaluator
            .AddedWorkloadRequiresApproval(candidateManifest, "wl").Should().BeFalse(
                "the permit's added-workload verdict reads the DECLARATION overload — an auto-update has no operator "
                + "values and no actor to satisfy an approval, and this row of the caller table is asserted unchanged");
    }

    private static IReadOnlyList<WorkloadManifest> ApprovalCorpusManifests() =>
    [
        ManifestWith(),
        ManifestWith(network: new WorkloadNetwork { Mdns = true }),
        ManifestWith(network: new WorkloadNetwork { Ipv6Required = true }),
        ManifestWith(network: NetworkWith(hostNetwork: false, slots: 0)),
        ManifestWith(network: NetworkWith(hostNetwork: true, slots: 0)),
        ManifestWith(network: NetworkWith(hostNetwork: false, slots: 1)),
        ManifestWith(network: NetworkWith(hostNetwork: false, slots: 2)),
        ManifestWith(network: NetworkWith(hostNetwork: true, slots: 1)),
        ManifestWith(privileges: new WorkloadPrivileges { Privileged = true }),
        ManifestWith(privileges: new WorkloadPrivileges { RunAsRoot = true }),
        ManifestWith(privileges: new WorkloadPrivileges { HostDbus = true }),
        ManifestWith(privileges: new WorkloadPrivileges { TunDevice = true }),
        ManifestWith(privileges: new WorkloadPrivileges { Capabilities = new[] { WorkloadCapability.SysAdmin } }),
        ManifestWith(privileges: new WorkloadPrivileges
        {
            Devices = new[] { new WorkloadDevice { Parameter = "serialPath" } },
        }),
        ManifestWith(privileges: new WorkloadPrivileges
        {
            NodeLocalState = new NodeLocalState { Subdir = "keys", Criticality = VolumeCriticality.Critical },
        }),
        ManifestWith(unsupportedPodPatch: true),
    ];

    private static IReadOnlyList<IReadOnlyDictionary<string, string?>?> ApprovalCorpusParameterMaps() =>
    [
        null,
        new Dictionary<string, string?>(StringComparer.Ordinal),
        Map(("network.mode", "cluster")),
        Map(("network.mode", "hostNetwork")),
        Map(("network.mode", "operatorNetwork")),
        Map(("network.mode", "operatorNetwork"), ("network.attachments", "iot-macvlan")),
        Map(("network.mode", null)),
        Map(("network.mode", "")),
        Map(("network.mode", "   ")),
        Map(("network.mode", "banana")),
        Map(("network.mode", "OperatorNetwork")),
        Map(("network.attachments", "iot-macvlan")),
        Map(("network.Mode", "operatorNetwork"), ("networkMode", "operatorNetwork")),
    ];

    private static Dictionary<string, string?> Map(params (string Key, string? Value)[] entries)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            map[key] = value;
        }
        return map;
    }

    private static string Describe(IReadOnlyDictionary<string, string?>? map)
        => map is null ? "<null>" : "{" + string.Join(", ", map.Select(kvp => $"{kvp.Key}={kvp.Value ?? "<null>"}")) + "}";

    private static string Describe(WorkloadManifest manifest)
        => $"hostNetwork={manifest.Network?.HostNetwork ?? false}, slots={manifest.Network?.Attachments.Count ?? 0}, "
            + $"privileges={manifest.Privileges is not null}, patch={manifest.UnsupportedPodPatch is not null}";

    private static WorkloadNetwork NetworkWith(bool hostNetwork, int slots) => new()
    {
        HostNetwork = hostNetwork,
        Attachments = Enumerable.Range(0, slots)
            .Select(i => new WorkloadNetworkAttachmentSlot { Parameter = $"lan{i}" })
            .ToList(),
    };

    private static WorkloadConsentDecision Evaluate(WorkloadPrivilegeRequirements desired, WorkloadPrivilegeRequirements? consented)
        => WorkloadConsentGate.Evaluate(
            desired, consented, neverDeployed: false, desiredIsPrivileged: WorkloadConsentGate.IsPrivileged(desired));

    private static WorkloadPrivilegeRequirements Profile(
        WorkloadKind kind = WorkloadKind.Service,
        bool hostNetwork = false,
        bool mdns = false,
        bool ipv6Required = false,
        bool privileged = false,
        bool runAsRoot = false,
        bool hostDbus = false,
        bool tunDevice = false,
        IReadOnlyCollection<string>? capabilities = null,
        IReadOnlyCollection<string>? devicePaths = null,
        IReadOnlyCollection<string>? dbusPaths = null,
        VolumeCriticality? nodeLocalState = null,
        IReadOnlyList<VolumeRequirement>? volumes = null)
        => new()
        {
            Kind = kind,
            HostNetwork = hostNetwork,
            Mdns = mdns,
            Ipv6Required = ipv6Required,
            Privileged = privileged,
            RunAsRoot = runAsRoot,
            HostDbus = hostDbus,
            TunDevice = tunDevice,
            Capabilities = new HashSet<string>(capabilities ?? Array.Empty<string>(), StringComparer.Ordinal),
            DevicePaths = new HashSet<string>(devicePaths ?? Array.Empty<string>(), StringComparer.Ordinal),
            DbusPaths = new HashSet<string>(dbusPaths ?? Array.Empty<string>(), StringComparer.Ordinal),
            NodeLocalState = nodeLocalState is { } c ? new NodeLocalStateRequirement { Criticality = c } : null,
            Volumes = volumes ?? Array.Empty<VolumeRequirement>(),
        };

    private static VolumeRequirement Vol(string id)
        => new() { Id = id, Size = "1Gi", Criticality = VolumeCriticality.Recoverable };

    private static readonly UnsupportedPodPatch PodPatch =
        System.Text.Json.JsonSerializer.Deserialize<UnsupportedPodPatch>(
            """[{"op":"add","path":"/spec/template/spec/hostPID","value":true}]""")!;

    private static WorkloadManifest ManifestWith(
        WorkloadPrivileges? privileges = null,
        WorkloadNetwork? network = null,
        bool unsupportedPodPatch = false) => new()
    {
        Id = "wl",
        DisplayName = "Test",
        Image = new WorkloadImage { Ref = "registry.example/x", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.SingleNode,
        Network = network,
        Privileges = privileges,
        UnsupportedPodPatch = unsupportedPodPatch ? PodPatch : null,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };
}
