using AwesomeAssertions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Domain.Network;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;

using Reeve.Workloads.Domain;
namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceWorkloadApproveGateTests
{
    [Fact]
    public void No_deployment_section_does_NOT_require_approval()
    {
        WorkloadDeploymentConsent.DeploymentRequiresApproval(null)
            .Should().BeFalse("a plugin with no deployment section is not a workload deployment at all.");
    }

    [Fact]
    public void A_non_privileged_deployment_does_NOT_require_approval()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads = [MakeWorkload("web", privileges: null)],
        };

        WorkloadDeploymentConsent.DeploymentRequiresApproval(deployment)
            .Should().BeFalse("a deployment whose every workload is non-privileged does not require workloads.approve.");
    }

    [Theory]
    [MemberData(nameof(PrivilegedWorkloadCases))]
    public void A_deployment_with_any_privileged_workload_requires_approval(WorkloadPrivileges privileges)
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads =
            [
                MakeWorkload("web", privileges: null),
                MakeWorkload("agent", privileges: privileges),
            ],
        };

        WorkloadDeploymentConsent.DeploymentRequiresApproval(deployment)
            .Should().BeTrue("a deployment is privileged if ANY of its workloads is privileged.");
    }

    public static TheoryData<WorkloadPrivileges> PrivilegedWorkloadCases() => new()
    {
        new WorkloadPrivileges { Privileged = true },
        new WorkloadPrivileges { RunAsRoot = true },
        new WorkloadPrivileges { HostDbus = true },
        new WorkloadPrivileges { TunDevice = true },
        new WorkloadPrivileges { Capabilities = [WorkloadCapability.NetAdmin] },
        new WorkloadPrivileges { Capabilities = [WorkloadCapability.SysAdmin] },
        new WorkloadPrivileges { Devices = [new WorkloadDevice { Parameter = "serialPort" }] },
        new WorkloadPrivileges
        {
            NodeLocalState = new NodeLocalState { Subdir = "keys", Criticality = VolumeCriticality.Critical },
        },
    };

    [Fact]
    public void An_fsGroup_only_install_is_refused_to_a_caller_without_approve()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads = [MakeWorkload("web", new WorkloadPrivileges { FsGroup = 4242 })],
        };

        var requiresApproval = WorkloadDeploymentConsent.DeploymentRequiresApproval(deployment);

        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: requiresApproval, callerHoldsApprove: false, consentAcknowledged: true)
            .Should().Be(WorkloadApprovalGateResult.MissingApprovePermission);
    }

    [Fact]
    public void A_hostNetwork_only_deployment_requires_approval()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads =
            [
                MakeWorkload("web", privileges: null, network: new WorkloadNetwork { HostNetwork = true }),
            ],
        };

        WorkloadDeploymentConsent.DeploymentRequiresApproval(deployment)
            .Should().BeTrue("a hostNetwork-only deployment is on the red list and must require workloads.approve.");
    }

    [Fact]
    public void A_bare_network_flag_that_is_not_hostNetwork_does_NOT_require_approval()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads =
            [
                MakeWorkload("web", privileges: null, network: new WorkloadNetwork { Mdns = true, Ipv6Required = true }),
            ],
        };

        WorkloadDeploymentConsent.DeploymentRequiresApproval(deployment)
            .Should().BeFalse("mDNS / IPv6 are informational, not red-list — no over-refusal.");
    }

    [Fact]
    public void An_unsupportedPodPatch_only_deployment_requires_approval()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads =
            [
                MakeWorkload("web", privileges: null,
                    unsupportedPodPatch: MakePatch("""[ { "op": "add", "path": "/spec/template/spec/hostPID", "value": true } ]""")),
            ],
        };

        WorkloadDeploymentConsent.DeploymentRequiresApproval(deployment)
            .Should().BeTrue("a raw pod-spec override is a red-list escape hatch and must require workloads.approve.");
    }

    [Fact]
    public void Non_privileged_deployment_is_always_allowed_even_without_approve_or_ack()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: false, callerHoldsApprove: false, consentAcknowledged: false)
            .Should().Be(WorkloadApprovalGateResult.Allowed,
                "a non-privileged / non-deployment install is unaffected by the workloads.approve gate.");
    }

    [Fact]
    public void Privileged_deployment_with_approve_and_ack_is_allowed()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: true, consentAcknowledged: true)
            .Should().Be(WorkloadApprovalGateResult.Allowed,
                "a privileged deployment approved by a workloads.approve holder who acknowledged the consent panel proceeds.");
    }

    [Fact]
    public void Privileged_deployment_without_approve_is_refused_missing_permission()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: false, consentAcknowledged: true)
            .Should().Be(WorkloadApprovalGateResult.MissingApprovePermission,
                "installing a privileged deployment requires the caller to hold workloads.approve.");
    }

    [Fact]
    public void Privileged_deployment_without_ack_is_refused_missing_acknowledgement()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: true, consentAcknowledged: false)
            .Should().Be(WorkloadApprovalGateResult.MissingAcknowledgement,
                "a privileged deployment requires the operator to have seen + acknowledged the consent panel.");
    }

    [Fact]
    public void Privileged_deployment_without_approve_or_ack_is_refused_permission_first()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: false, consentAcknowledged: false)
            .Should().Be(WorkloadApprovalGateResult.MissingApprovePermission,
                "with neither permission nor acknowledgement the install is refused (permission denial dominates).");
    }

    [Fact]
    public void Auto_update_of_a_privileged_deployment_is_NOT_refused_by_the_approve_gate()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: false, consentAcknowledged: false, isAutoUpdate: true)
            .Should().Be(WorkloadApprovalGateResult.Allowed,
                "an auto-update must bypass the operator-initiated approve+ack gate and reach the permit gate.");
    }

    [Fact]
    public void Operator_initiated_privileged_install_still_requires_approve_and_ack()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: false, consentAcknowledged: false, isAutoUpdate: false)
            .Should().Be(WorkloadApprovalGateResult.MissingApprovePermission,
                "an operator-initiated privileged install remains fully gated.");

        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: true, consentAcknowledged: false, isAutoUpdate: false)
            .Should().Be(WorkloadApprovalGateResult.MissingAcknowledgement,
                "an operator-initiated privileged install still requires the consent-panel acknowledgement.");
    }

    [Fact]
    public void Auto_update_of_a_non_privileged_deployment_is_allowed_like_before()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: false, callerHoldsApprove: false, consentAcknowledged: false, isAutoUpdate: true)
            .Should().Be(WorkloadApprovalGateResult.Allowed);
    }

    [Fact]
    public void Privileged_update_already_covered_by_the_recorded_consent_is_allowed_without_a_fresh_ack()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: true, consentAcknowledged: false,
            isAutoUpdate: false, consentCoveredByPriorInstall: true)
            .Should().Be(WorkloadApprovalGateResult.Allowed,
                "an update that escalates nothing beyond the recorded consent needs no fresh acknowledgement.");
    }

    [Fact]
    public void A_covered_consent_does_NOT_substitute_for_the_approve_permission()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: false, consentAcknowledged: false,
            isAutoUpdate: false, consentCoveredByPriorInstall: true)
            .Should().Be(WorkloadApprovalGateResult.MissingApprovePermission,
                "coverage by a prior consent never stands in for the human RBAC code.");
    }

    [Fact]
    public void The_new_axis_defaults_to_FALSE_so_every_existing_caller_keeps_demanding_the_ack()
    {
        WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
            deploymentRequiresApproval: true, callerHoldsApprove: true, consentAcknowledged: false)
            .Should().Be(WorkloadApprovalGateResult.MissingAcknowledgement,
                "the default must keep the fail-closed behaviour.");
    }

    [Fact]
    public void No_recorded_profile_is_NOT_covered()
    {
        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(null, Profile(Privileged()))
            .Should().BeFalse("with no recorded consent there is nothing for the update to be covered by.");
    }

    [Fact]
    public void An_IDENTICAL_privilege_set_is_covered()
    {
        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(Profile(Privileged()), Profile(Privileged()))
            .Should().BeTrue("an unchanged privilege set escalates nothing.");
    }

    [Fact]
    public void An_ADDED_capability_is_NOT_covered()
    {
        var stored = Profile(new WorkloadPrivileges { RunAsRoot = true, Capabilities = [WorkloadCapability.NetAdmin] });
        var candidate = Profile(new WorkloadPrivileges { RunAsRoot = true, Capabilities = [WorkloadCapability.NetAdmin, WorkloadCapability.SysAdmin] });

        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(stored, candidate)
            .Should().BeFalse("a capability the operator never approved is exactly what the ack exists to catch.");
    }

    [Fact]
    public void A_NARROWED_privilege_set_is_covered()
    {
        var stored = Profile(new WorkloadPrivileges { RunAsRoot = true, Capabilities = [WorkloadCapability.NetAdmin] });
        var candidate = Profile(new WorkloadPrivileges { RunAsRoot = false, Capabilities = [] });

        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(stored, candidate)
            .Should().BeTrue("a narrowing needs no fresh approval.");
    }

    [Fact]
    public void An_ADDED_workload_is_NOT_covered()
    {
        var stored = Profile(Privileged());
        var candidate = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            new DeploymentManifest
            {
                SchemaVersion = 1,
                Workloads = [MakeWorkload("adapter", Privileged()), MakeWorkload("sidecar", Privileged())],
            },
            null,
            KubernetesProvider.Descriptor);

        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(stored, candidate)
            .Should().BeFalse("a workload the recorded consent never mentioned cannot be covered by it.");
    }

    [Fact]
    public void A_REMOVED_workload_is_covered()
    {
        var stored = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            new DeploymentManifest
            {
                SchemaVersion = 1,
                Workloads = [MakeWorkload("adapter", Privileged()), MakeWorkload("sidecar", Privileged())],
            },
            null,
            KubernetesProvider.Descriptor);

        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(stored, Profile(Privileged()))
            .Should().BeTrue("dropping a workload is a narrowing of the deployment, not an escalation.");
    }

    [Theory]
    [InlineData("lan-a", "lan-a", true)]
    [InlineData("lan-a,lan-b", "lan-a,lan-b", true)]
    [InlineData("lan-a", "lan-a,lan-b", false)]
    [InlineData("lan-a", "lan-b", false)]
    [InlineData("lan-a,lan-b", "lan-a", false)]
    [InlineData("lan-a,lan-b", "lan-b,lan-a", false)]
    public void An_operator_network_install_is_covered_only_on_the_consented_attachment_names(
        string consented, string requested, bool covered)
    {
        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(OnNetworksProfile(consented), OnNetworksProfile(requested))
            .Should().Be(covered, "the recorded consent names the networks the operator accepted, in order, so any other list needs fresh consent.");
    }

    [Fact]
    public void A_provider_that_records_no_attachment_verdict_still_covers_the_consented_names()
    {
        var deployment = AttachedDeployment();
        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            deployment, OnNetworks("lan-a"), Reeve.Workloads.Providers.Manual.ManualProvider.Descriptor);

        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(profile, profile)
            .Should().BeTrue("the consented names live in the consent record, which every provider writes.");
    }

    [Fact]
    public void An_operator_network_install_with_no_recorded_attachment_names_is_NOT_covered()
    {
        var consented = OnNetworksProfile("lan-a");
        var recordedBeforeNames = consented with { AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) };

        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(recordedBeforeNames, consented)
            .Should().BeFalse("with no record of which networks were accepted, nothing proves the requested ones were.");
    }

    private static readonly Reeve.Workloads.Core.WorkloadParameterSecretCodec ParameterCodec = new(
        Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("approve-gate-tests"));

    private static ConsentedDeploymentProfile EffectiveProfile(
        IReadOnlyDictionary<string, string?> deployed, IReadOnlyDictionary<string, string?> submitted)
    {
        var deployment = AttachedDeployment();
        var candidates = Reeve.Infrastructure.Secrets.WorkloadSecretBindingPolicy.BuildCandidates(
            deployment.Workloads,
            new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal) { ["adapter"] = deployed },
            submitted, ParameterCodec);
        return WorkloadDeploymentConsent.DeriveEffectiveConsentedDeploymentProfile(
            deployment, WorkloadDeploymentParameters.EffectiveParametersByWorkload(candidates), KubernetesProvider.Descriptor);
    }

    [Fact]
    public void An_update_given_no_networks_is_judged_on_the_networks_its_instance_runs_on()
    {
        var effective = EffectiveProfile(OnNetworks("lan-a"), new Dictionary<string, string?>(StringComparer.Ordinal));

        effective.AttachmentNames["adapter"].Should().Equal("lan-a");
        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(OnNetworksProfile("lan-a"), effective).Should().BeTrue();
    }

    [Fact]
    public void An_update_given_other_networks_is_judged_on_the_networks_it_was_given()
    {
        var effective = EffectiveProfile(OnNetworks("lan-a"), OnNetworks("lan-b"));

        effective.AttachmentNames["adapter"].Should().Equal("lan-b");
        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(OnNetworksProfile("lan-a"), effective).Should().BeFalse();
    }

    private static DeploymentManifest HostPathDeployment() => new()
    {
        SchemaVersion = 1,
        Workloads =
        [
            MakeWorkload("adapter", new WorkloadPrivileges
            {
                HostPaths = [new WorkloadHostPath { Parameter = "usbSys", MountPath = "/host/sys/bus/usb" }],
            }) with
            {
                Parameters = [new WorkloadParameter { Name = "usbSys", Type = WorkloadParameterType.Text }],
            },
        ],
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> StoredValueTheReleaseRejects =
        new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal)
        {
            ["adapter"] = new Dictionary<string, string?>(StringComparer.Ordinal) { ["usbSys"] = "/etc" },
        };

    [Fact]
    public void An_auto_update_whose_release_rejects_a_stored_value_is_judged_as_before_and_goes_on_to_the_review()
    {
        var (requiresApproval, candidate) = WorkloadDeploymentConsent.JudgeConsentCandidate(
            HostPathDeployment(), StoredValueTheReleaseRejects, null, KubernetesProvider.Descriptor, isAutoUpdate: true);

        requiresApproval.Should().Be(WorkloadDeploymentConsent.DeploymentRequiresApproval(
            HostPathDeployment(), null, KubernetesProvider.Descriptor));
        candidate.Should().BeEquivalentTo(WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            HostPathDeployment(), null, KubernetesProvider.Descriptor));
    }

    [Fact]
    public void An_operator_update_whose_release_rejects_a_stored_value_is_refused()
    {
        var act = () => WorkloadDeploymentConsent.JudgeConsentCandidate(
            HostPathDeployment(), StoredValueTheReleaseRejects, null, KubernetesProvider.Descriptor, isAutoUpdate: false);

        act.Should().Throw<Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException>()
            .Which.ParameterName.Should().Be("usbSys");
    }

    private static ConsentedDeploymentProfile OnNetworksProfile(string attachments)
        => WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(AttachedDeployment(), OnNetworks(attachments), KubernetesProvider.Descriptor);

    private static DeploymentManifest AttachedDeployment() => new()
    {
        SchemaVersion = 1,
        Workloads =
        [
            MakeWorkload(
                "adapter",
                privileges: null,
                network: new WorkloadNetwork { Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "net.iot" }] }) with
            {
                Parameters = [new WorkloadParameter { Name = "net.iot", Type = WorkloadParameterType.NetworkAttachment }],
            },
        ],
    };

    private static Dictionary<string, string?> OnNetworks(string attachments) => new(StringComparer.Ordinal)
    {
        [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = attachments,
    };

    private static WorkloadPrivileges Privileged() =>
        new() { RunAsRoot = true, Capabilities = [WorkloadCapability.NetAdmin] };

    private static Reeve.Domain.Workloads.ConsentedDeploymentProfile Profile(
        WorkloadPrivileges privileges, string? imageDigest = null) =>
        WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            new DeploymentManifest
            {
                SchemaVersion = 1,
                Workloads = [MakeWorkload("adapter", privileges, imageDigest: imageDigest)],
            },
            null,
            KubernetesProvider.Descriptor);

    [Fact]
    public void A_privileged_workloads_IMAGE_DIGEST_bump_STAYS_covered()
    {
        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(
            Profile(Privileged(), DefaultImageDigest),
            Profile(Privileged(), OtherImageDigest))
            .Should().BeTrue("a moved image digest no longer withholds the permit, whatever the privilege set.");
    }

    [Fact]
    public void A_NON_privileged_workloads_image_digest_bump_stays_covered()
    {
        var plain = new WorkloadPrivileges();
        WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(
            Profile(plain, DefaultImageDigest),
            Profile(plain, OtherImageDigest))
            .Should().BeTrue("a non-privileged image update is not an escalation.");
    }

    private const string DefaultImageDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherImageDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static WorkloadManifest MakeWorkload(
        string id,
        WorkloadPrivileges? privileges,
        WorkloadNetwork? network = null,
        UnsupportedPodPatch? unsupportedPodPatch = null,
        string? imageDigest = null) => new()
    {
        Id = id,
        DisplayName = id,
        Image = new WorkloadImage { Ref = "registry.example.com/acme/img", Digest = imageDigest ?? DefaultImageDigest },
        Kind = WorkloadKind.Service,
        Privileges = privileges,
        Network = network,
        UnsupportedPodPatch = unsupportedPodPatch,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    private static UnsupportedPodPatch MakePatch(string rawJson)
    {
        var body = System.Text.Json.JsonElement.Parse(rawJson);
        return new UnsupportedPodPatch { RawJson = rawJson, Body = body };
    }
}
