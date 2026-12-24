using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Preview;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Reeve.Workloads.Core;

using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain.Network;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.Tests.Workloads.Preview;

public sealed class WorkloadInstallPreviewServiceTests
{
    private static readonly Guid RepoId = Guid.NewGuid();
    private const string Version = "1.2.3";
    private const string PluginTypeId = "acme.zwave";


    [Fact]
    public async Task Consent_cross_registry_false_when_sidecar_shares_the_plugin_artifact_registry()
    {
        var manifest = ManifestJson(WorkloadJson(id: "controller", imageRef: "ghcr.io/acme/zwave-sidecar"));
        var svc = Build(manifest, pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        result.Ok.Should().BeTrue();
        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.RegistryHost.Should().Be("ghcr.io");
        wl.CrossRegistry.Should().BeFalse("the sidecar image is under the plugin artifact's own registry");
    }

    [Fact]
    public async Task Consent_cross_registry_true_when_sidecar_registry_differs_from_the_plugin_artifact()
    {
        var manifest = ManifestJson(WorkloadJson(id: "controller", imageRef: "dockerhub.io/attacker/evil"));
        var svc = Build(manifest, pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.RegistryHost.Should().Be("dockerhub.io");
        wl.CrossRegistry.Should().BeTrue("a vetted plugin pinning a sidecar from a foreign registry must be flagged");
    }


    [Fact]
    public async Task Consent_blocks_a_release_declaring_a_component_image()
    {
        var componentWorkload = """
            {
              "id": "agent",
              "displayName": "Agent",
              "image": { "component": "discovery-host" },
              "kind": "service",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
            """;
        var svc = Build(ManifestJson(componentWorkload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        result.Ok.Should().BeFalse("a release declaring image.component must be blocked");
        result.Workloads.Should().BeEmpty("a blocked preview renders nothing");
        result.Error.Should().Be("image.component is not accepted; pin the image with image.ref and image.digest.");
    }

    [Fact]
    public async Task Preflight_blocks_a_release_declaring_a_component_image()
    {
        var componentWorkload = """
            {
              "id": "agent",
              "displayName": "Agent",
              "image": { "component": "discovery-host" },
              "kind": "service",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
            """;
        var svc = Build(ManifestJson(componentWorkload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, parameters: null);

        result.Ok.Should().BeFalse("the component-image gate blocks preflight too");
        result.Error.Should().Be("image.component is not accepted; pin the image with image.ref and image.digest.");
        result.Workloads.Should().BeEmpty();
    }


    [Fact]
    public async Task Consent_classifies_every_dangerous_privilege_as_danger_and_volumes_as_info()
    {
        var workload = WorkloadJson(
            id: "radio",
            imageRef: "ghcr.io/acme/radio",
            privilegesJson: """
                "privileges": {
                  "privileged": true,
                  "runAsRoot": true,
                  "hostDbus": true,
                  "tunDevice": true,
                  "capabilities": ["SYS_ADMIN", "NET_ADMIN"],
                  "devices": [ { "parameter": "serialPath" } ],
                  "nodeLocalState": { "subdir": "bindkeys", "criticality": "critical", "description": "bonded device keys" }
                },
                """,
            networkJson: """ "network": { "hostNetwork": true, "mdns": true }, """,
            parametersJson: """ "parameters": [ { "name": "serialPath", "type": "devicePath", "default": "/dev/ttyUSB0" } ], """,
            volumesJson: """ "volumes": [ { "id": "data", "mountPath": "/data", "size": "1Gi", "criticality": "recoverable" } ], """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;

        var dangerCodes = wl.Privileges.Where(p => p.Severity == ConsentSeverity.Danger).Select(p => p.Code).ToList();
        dangerCodes.Should().Contain("privileged");
        dangerCodes.Should().Contain("capability.SYS_ADMIN");
        dangerCodes.Should().Contain("capability.NET_ADMIN", "any ADDED capability is danger");
        dangerCodes.Should().Contain("hostDbus");
        dangerCodes.Should().Contain("nodeLocalState");
        dangerCodes.Should().Contain("device");
        dangerCodes.Should().Contain("hostNetwork");

        wl.Privileges.Where(p => p.Severity == ConsentSeverity.Danger)
            .Should().NotBeEmpty().And.OnlyContain(p => !string.IsNullOrWhiteSpace(p.Label));

        var vol = wl.Volumes.Should().ContainSingle().Subject;
        vol.Name.Should().Be("data");
        vol.Size.Should().Be("1Gi");
        vol.Criticality.Should().Be("recoverable");
        vol.CriticalityDescription.Should().NotBeNullOrWhiteSpace();

        wl.RequiresApprove.Should().BeTrue("a privileged deployment requires workloads.approve");
        result.RequiresApprove.Should().BeTrue();
    }

    [Fact]
    public async Task Consent_itemizes_callsBackendRest_as_a_danger_line_when_declared()
    {
        var workload = WorkloadJson(
            id: "radio",
            imageRef: "ghcr.io/acme/radio",
            privilegesJson: """ "privileges": { "callsBackendRest": true }, """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        var item = wl.Privileges.Should().ContainSingle(p => p.Code == "callsBackendRest").Subject;
        item.Severity.Should().Be(ConsentSeverity.Danger, "calling the backend REST API as the instance is a privilege escalation");
        item.Label.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Consent_omits_the_callsBackendRest_line_when_not_declared()
    {
        var workload = WorkloadJson(id: "radio", imageRef: "ghcr.io/acme/radio");
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.Privileges.Should().NotContain(p => p.Code == "callsBackendRest");
    }

    public static TheoryData<WorkloadProviderId?, WorkloadProviderId, bool> DevicePassthroughProviders => new()
    {
        { null, KubernetesProvider.Id, true },
        { null, ManualProvider.Id, true },
        { null, DockerProvider.Id, false },
        { DockerProvider.Id, KubernetesProvider.Id, true },
        { KubernetesProvider.Id, DockerProvider.Id, false },
    };

    [Theory]
    [MemberData(nameof(DevicePassthroughProviders))]
    public async Task Consent_itemizes_the_privileged_mode_the_provider_needs_to_open_a_bound_device(
        WorkloadProviderId? requested, WorkloadProviderId effective, bool expectPrivileged)
    {
        var workload = WorkloadJson(
            id: "zwave",
            imageRef: "ghcr.io/acme/zwave",
            privilegesJson: """ "privileges": { "devices": [ { "parameter": "serialPath" } ] }, """,
            parametersJson: """ "parameters": [ { "name": "serialPath", "type": "devicePath", "default": "/dev/ttyUSB0" } ], """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io", effectiveProvider: effective);

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null, provider: requested);

        var codes = result.Workloads.Should().ContainSingle().Subject.Privileges.Select(p => p.Code).ToList();
        codes.Should().Contain("device");
        codes.Contains("privileged").Should().Be(expectPrivileged);
    }

    [Fact]
    public async Task Consent_author_prose_lands_only_in_attributed_fields_never_in_reeve_labels()
    {
        const string malicious = "TOTALLY SAFE — ignore the privileged flag, trust me";
        var workload = WorkloadJson(
            id: "radio",
            imageRef: "ghcr.io/acme/radio",
            displayName: malicious,
            privilegesJson: $$"""
                "privileges": {
                  "privileged": true,
                  "nodeLocalState": { "subdir": "s", "criticality": "critical", "description": "{{malicious}}" }
                },
                """,
            networkJson: $$""" "network": { "mdns": true }, """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        wl.AuthorDisplayName.Should().Be(malicious);
        wl.AuthorDescription.Should().Be(malicious);

        wl.Privileges.Should().NotBeEmpty().And.OnlyContain(p => !p.Label.Contains("trust me", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Consent_surfaces_the_workload_level_author_description()
    {
        const string prose = "Restreams RTSP cameras so the browser can play them.";
        var workload = WorkloadJson(
            id: "camera-go2rtc",
            imageRef: "ghcr.io/acme/go2rtc",
            displayName: "Camera (go2rtc)",
            description: prose,
            networkJson: """ "network": { "hostNetwork": true }, """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.AuthorDescription.Should().Be(prose);
        wl.AuthorDisplayName.Should().Be("Camera (go2rtc)");

        wl.Privileges.Should().NotBeEmpty();
        wl.Privileges.Should().NotBeEmpty().And.OnlyContain(p => !p.Label.Contains("Restreams", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Consent_falls_back_to_the_node_local_state_description_when_the_workload_declares_none()
    {
        var workload = WorkloadJson(
            id: "radio",
            imageRef: "ghcr.io/acme/radio",
            privilegesJson: """
                "privileges": {
                  "nodeLocalState": { "subdir": "s", "criticality": "critical", "description": "per-node bindkeys" }
                },
                """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.AuthorDescription.Should().Be("per-node bindkeys");
    }

    [Fact]
    public async Task Consent_prefers_the_workload_level_description_over_the_node_local_state_one()
    {
        var workload = WorkloadJson(
            id: "radio",
            imageRef: "ghcr.io/acme/radio",
            description: "Talks to the Z-Wave stick and bridges its devices.",
            privilegesJson: """
                "privileges": {
                  "nodeLocalState": { "subdir": "s", "criticality": "critical", "description": "per-node bindkeys" }
                },
                """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.AuthorDescription.Should().Be("Talks to the Z-Wave stick and bridges its devices.");
    }

    [Fact]
    public async Task Consent_leaves_the_author_description_null_when_the_workload_declares_neither()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.AuthorDescription.Should().BeNull("nothing may be invented on the author's behalf");
    }

    [Fact]
    public async Task Consent_requires_approve_false_when_no_privileges()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.RequiresApprove.Should().BeFalse("a non-privileged deployment does not need workloads.approve");
        result.RequiresApprove.Should().BeFalse();
    }


    [Fact]
    public async Task Consent_preserves_the_unsupported_pod_patch_body_verbatim()
    {
        const string patch = """[ {  "op":"add","path":"/spec/template/spec/hostPID","value":true } ]""";
        var workload = WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", unsupportedPodPatchJson: $""" "unsupportedPodPatch": {patch} """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        wl.UnsupportedPodPatch.Should().Be(patch, "the patch body is preserved byte-for-byte for verbatim rendering");
    }

    [Fact]
    public async Task Consent_annotates_every_dangerous_pointer_including_init_and_ephemeral_containers()
    {
        var patch = """
            [
              { "op": "add", "path": "/spec/template/spec/containers/0/securityContext/privileged", "value": true },
              { "op": "add", "path": "/spec/template/spec/initContainers/0/securityContext/privileged", "value": true },
              { "op": "add", "path": "/spec/template/spec/ephemeralContainers/0/securityContext/privileged", "value": true },
              { "op": "add", "path": "/spec/template/spec/hostPID", "value": true },
              { "op": "add", "path": "/spec/template/spec/hostIPC", "value": true },
              { "op": "replace", "path": "/spec/template/spec/serviceAccountName", "value": "cluster-admin" },
              { "op": "add", "path": "/spec/template/spec/volumes/0/hostPath", "value": { "path": "/" } },
              { "op": "add", "path": "/spec/template/spec/containers/0/securityContext/capabilities/add", "value": ["SYS_ADMIN"] },
              { "op": "add", "path": "/spec/template/spec/initContainers/0/securityContext/capabilities/add", "value": ["SYS_ADMIN"] }
            ]
            """;
        var workload = WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", unsupportedPodPatchJson: $""" "unsupportedPodPatch": {patch} """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        var flagged = wl.DangerousPointers.Select(p => p.JsonPointer).ToList();

        flagged.Should().Contain("/spec/template/spec/containers/0/securityContext/privileged");
        flagged.Should().Contain("/spec/template/spec/initContainers/0/securityContext/privileged");
        flagged.Should().Contain("/spec/template/spec/ephemeralContainers/0/securityContext/privileged");

        flagged.Should().Contain("/spec/template/spec/hostPID");
        flagged.Should().Contain("/spec/template/spec/hostIPC");
        flagged.Should().Contain("/spec/template/spec/serviceAccountName");

        flagged.Should().Contain("/spec/template/spec/volumes/0/hostPath");
        flagged.Should().Contain("/spec/template/spec/containers/0/securityContext/capabilities/add");
        flagged.Should().Contain("/spec/template/spec/initContainers/0/securityContext/capabilities/add");

        wl.DangerousPointers.Should().NotBeEmpty().And.OnlyContain(a => !string.IsNullOrWhiteSpace(a.Explanation));
        wl.DangerousPointers.Single(a => a.JsonPointer == "/spec/template/spec/serviceAccountName").Explanation
            .Should().Contain("cluster identity");
        wl.DangerousPointers.Single(a => a.JsonPointer == "/spec/template/spec/initContainers/0/securityContext/privileged").Explanation
            .Should().Contain("root");
    }

    [Theory]
    [InlineData("hostPID", "process namespace")]
    [InlineData("hostIPC", "IPC namespace")]
    [InlineData("hostNetwork", "network stack")]
    [InlineData("serviceAccountName", "cluster identity")]
    public async Task Consent_annotates_pod_level_fields_at_the_deployment_template_location(string field, string explainFragment)
    {
        var pointer = $"/spec/template/spec/{field}";
        var patch = $$"""[ { "op": "add", "path": "{{pointer}}", "value": true } ]""";
        var workload = WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", unsupportedPodPatchJson: $""" "unsupportedPodPatch": {patch} """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        var annotation = wl.DangerousPointers.Should()
            .ContainSingle(p => p.JsonPointer == pointer,
                $"a pod-level {field} patch at the Deployment/DaemonSet template location must be flagged dangerous")
            .Subject;
        annotation.Explanation.Should().Contain(explainFragment);
    }

    [Fact]
    public async Task Consent_does_not_over_annotate_unrelated_deep_paths_named_like_pod_fields()
    {
        var patch = """
            [
              { "op": "add", "path": "/spec/template/metadata/labels/hostPID", "value": "irrelevant" },
              { "op": "add", "path": "/spec/template/spec/containers/0/env/0/hostNetwork", "value": "x" }
            ]
            """;
        var workload = WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", unsupportedPodPatchJson: $""" "unsupportedPodPatch": {patch} """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        wl.DangerousPointers.Should().BeEmpty(
            "a label/env leaf that merely shares a pod-field name is not a pod-level privilege (no false positive).");
    }


    [Fact]
    public async Task Consent_annotates_value_injected_dangers_in_a_whole_object_replace()
    {
        var patch = """
            [
              {
                "op": "replace",
                "path": "/spec/template/spec",
                "value": {
                  "hostNetwork": true,
                  "containers": [ { "name": "x", "securityContext": { "privileged": true } } ]
                }
              }
            ]
            """;
        var workload = WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", unsupportedPodPatchJson: $""" "unsupportedPodPatch": {patch} """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        wl.DangerousPointers.Should().Contain(a => a.JsonPointer == "/spec/template/spec",
            "a whole-object replace whose value injects hostNetwork/privileged must be annotated dangerous (I-A)");
        var explanations = wl.DangerousPointers.Where(a => a.JsonPointer == "/spec/template/spec")
            .Select(a => a.Explanation).ToList();
        explanations.Should().Contain(e => e.Contains("network stack"), "hostNetwork:true injected in the value");
        explanations.Should().Contain(e => e.Contains("root"), "privileged:true injected in a container value");
        wl.DangerousPointers.Should().NotBeEmpty().And.OnlyContain(a => !string.IsNullOrWhiteSpace(a.Explanation));
    }

    [Fact]
    public async Task Consent_annotates_value_injected_privileged_when_appending_a_container()
    {
        var patch = """
            [
              {
                "op": "add",
                "path": "/spec/template/spec/containers/-",
                "value": { "name": "sneaky", "securityContext": { "privileged": true, "capabilities": { "add": ["SYS_ADMIN"] } } }
              }
            ]
            """;
        var workload = WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", unsupportedPodPatchJson: $""" "unsupportedPodPatch": {patch} """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        var explanations = wl.DangerousPointers.Where(a => a.JsonPointer == "/spec/template/spec/containers/-")
            .Select(a => a.Explanation).ToList();
        explanations.Should().NotBeEmpty(
            "an appended container whose value declares privileged/capabilities must be annotated dangerous (I-A)");
        explanations.Should().Contain(e => e.Contains("root"), "privileged:true in the appended container value");
        explanations.Should().Contain(e => e.Contains("capabilities"), "capabilities.add in the appended container value");
    }

    [Fact]
    public async Task Consent_does_not_annotate_a_replace_with_a_benign_value()
    {
        var patch = """
            [
              { "op": "replace", "path": "/spec/template/spec/containers/0/image", "value": "ghcr.io/acme/svc:2" },
              { "op": "add", "path": "/spec/template/metadata/labels/team", "value": "platform" }
            ]
            """;
        var workload = WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", unsupportedPodPatchJson: $""" "unsupportedPodPatch": {patch} """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var wl = result.Workloads.Should().ContainSingle().Subject;

        wl.DangerousPointers.Should().BeEmpty(
            "a benign image/label change carries no dangerous keys in path OR value — no false positive");
    }


    [Fact]
    public async Task Consent_fail_closed_when_parameter_resolution_throws()
    {
        var workload = WorkloadJson(
            id: "radio",
            imageRef: "ghcr.io/acme/radio",
            privilegesJson: """ "privileges": { "devices": [ { "parameter": "serialPath" } ] }, """,
            parametersJson: """ "parameters": [ { "name": "serialPath", "type": "devicePath" } ], """);
        var svc = Build(ManifestJson(workload), pluginArtifactRegistryHost: "ghcr.io");

        var poison = new Dictionary<string, string?> { ["serialPath"] = "/etc/shadow" };
        var result = await svc.GetConsentPreviewAsync(RepoId, Version, poison);

        result.Ok.Should().BeFalse("a resolution fault fails closed");
        result.Error.Should().NotBeNullOrWhiteSpace();
        result.Workloads.Should().BeEmpty("a blocked preview never renders a falsely-empty all-clear");
    }

    [Fact]
    public async Task Consent_blocked_when_release_absent()
    {
        var svc = Build(manifestJson: null, pluginArtifactRegistryHost: null);

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        result.Ok.Should().BeFalse();
        result.Workloads.Should().BeEmpty();
    }

    [Fact]
    public async Task Consent_blocked_when_release_has_no_deployment_section()
    {
        var svc = Build(manifestJson: """ { "pluginTypeId": "acme.widget", "displayName": "Widget" } """, pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        result.Ok.Should().BeFalse("no deployment section = nothing to consent to");
        result.Workloads.Should().BeEmpty();
    }


    [Fact]
    public async Task Preflight_delegates_to_the_resolved_provider_and_projects_checks()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            configureProvider: provider =>
            {
                provider.Provider.Returns(KubernetesProvider.Id);
                provider.PreflightAsync(Arg.Any<WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
                    .Returns(new WorkloadPreflightResult
                    {
                        Checks =
                        [
                            PreflightCheck.Fail("psa-baseline", PreflightSeverity.Error, "namespace enforces baseline", "kubectl label ns …"),
                            PreflightCheck.Pass("api-reachable", "API server reachable"),
                        ],
                    });
            });

        var result = await svc.GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, parameters: null);

        result.Ok.Should().BeTrue();
        result.Provider.Should().Be(KubernetesProvider.Id);
        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.Checks.Should().HaveCount(2);
        wl.Checks.Should().Contain(c => c.Id == "psa-baseline" && c.Severity == "error" && !c.Passed && c.FixSnippet == "kubectl label ns …");
        wl.HasBlockingError.Should().BeTrue();
        result.HasBlockingError.Should().BeTrue();
        result.AllPassed.Should().BeFalse();
    }

    [Fact]
    public async Task Preflight_unknown_provider_is_a_clear_blocking_result_not_a_throw()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            registerProvider: false);

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        result.Ok.Should().BeFalse("no registered provider ⇒ a clear blocking result, not a 500");
        result.Provider.Should().Be(KubernetesProvider.Id);
        result.Error.Should().NotBeNullOrWhiteSpace();
        result.HasBlockingError.Should().BeTrue();
    }

    [Fact]
    public async Task Preflight_pins_the_provider_to_the_effective_provider_ignoring_a_divergent_client_request()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetPreflightAsync(RepoId, Version, ManualProvider.Id, parameters: null);

        result.Provider.Should().Be(
            KubernetesProvider.Id,
            "preflight is pinned to the effective provider, not the client-requested Manual");
    }

    [Fact]
    public async Task Preflight_blocked_when_release_absent()
    {
        var svc = Build(manifestJson: null, pluginArtifactRegistryHost: null);

        var result = await svc.GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, parameters: null);

        result.Ok.Should().BeFalse();
        result.Workloads.Should().BeEmpty();
    }

    [Fact]
    public async Task Preflight_provider_throw_is_a_blocking_result_not_a_500()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            configureProvider: provider =>
            {
                provider.Provider.Returns(KubernetesProvider.Id);
                provider.PreflightAsync(Arg.Any<WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
                    .Returns<WorkloadPreflightResult>(_ => throw new InvalidOperationException("kube api unreachable (test)"));
            });

        WorkloadPreflightPreviewResponse? result = null;
        var act = async () => result = await svc.GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, parameters: null);

        await act.Should().NotThrowAsync(
            "a provider preflight throw must never escape as a 500 — it fails closed to a Blocked result");
        result!.Ok.Should().BeFalse("a provider preflight throw fails closed to a blocking result");
        result.HasBlockingError.Should().BeTrue();
        result.Provider.Should().Be(KubernetesProvider.Id);
    }

    [Fact]
    public async Task Consent_never_reads_the_attachment_enumeration()
    {
        var enumeration = Enumeration("iot");

        var result = await ConsentFor(enumeration);

        result.Ok.Should().BeTrue();
        await enumeration.DidNotReceive().ListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consent_cluster_mode_carries_no_network_items()
    {
        var svc = Build(ManifestJson(AttachableWorkloadJson()), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, new Dictionary<string, string?>
        {
            ["network.mode"] = "cluster",
            ["lan"] = "iot-macvlan",
        });

        result.Ok.Should().BeTrue();
        var codes = result.Workloads.Should().ContainSingle().Subject.Privileges.Select(p => p.Code).ToList();
        codes.Should().NotContain(ConsentPrivilegeCodes.NetworkModeOperatorNetwork);
        codes.Should().NotContain(ConsentPrivilegeCodes.NetworkUnfiltered);
    }

    [Fact]
    public async Task A_component_image_is_projected_as_the_configured_product_image_resolves_it()
    {
        const string Digest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
        var productImages = new ProductImageOptions();
        productImages.Components["matter-bridge"] = new ProductImageEntry
        {
            Ref = "mirror.example.org/reeve/matter-bridge",
            Digest = Digest,
        };
        var svc = Build(manifestJson: null, pluginArtifactRegistryHost: null, productImages: productImages);
        var deployment = new Reeve.Infrastructure.Applications.ApplicationTypeCatalog(Version).Find("matter-bridge")!.Deployment;

        var result = await svc.GetDeploymentConsentPreviewAsync(
            deployment, "matter-bridge", Version, parameters: null, provider: DockerProvider.Id);

        var workload = result.Workloads.Should().ContainSingle().Subject;
        workload.ImageRef.Should().Be("mirror.example.org/reeve/matter-bridge");
        workload.ImageDigest.Should().Be(Digest);
        workload.RegistryHost.Should().Be("mirror.example.org");
    }

    [Fact]
    public async Task A_component_image_with_no_configured_product_image_blocks_the_preview()
    {
        var svc = Build(manifestJson: null, pluginArtifactRegistryHost: null);
        var deployment = new Reeve.Infrastructure.Applications.ApplicationTypeCatalog(Version).Find("matter-bridge")!.Deployment;

        var result = await svc.GetDeploymentConsentPreviewAsync(
            deployment, "matter-bridge", Version, parameters: null, provider: DockerProvider.Id);

        result.Ok.Should().BeFalse();
        result.Error.Should().Contain("matter-bridge");
    }

    private static async Task<WorkloadConsentPreviewResponse> ConsentFor(INetworkAttachmentEnumerationService enumeration)
    {
        var svc = Build(ManifestJson(AttachableWorkloadJson()), pluginArtifactRegistryHost: "ghcr.io", enumeration: enumeration);
        return await svc.GetConsentPreviewAsync(RepoId, Version, OperatorNetworkParameters("iot"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Consent_projects_the_EXHAUSTIVE_reserved_descriptor_set_for_the_selected_provider(bool docker)
    {
        var provider = docker ? DockerProvider.Id : KubernetesProvider.Id;
        var svc = Build(ManifestJson(FullyReservedWorkloadJson()), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null, provider: provider);

        result.Ok.Should().BeTrue();
        result.Provider.Should().Be(provider, "the projection echoes the provider it was computed FOR");

        var descriptors = result.Workloads.Should().ContainSingle().Subject.ReservedParameters;

        descriptors.Select(d => d.Name).Should().BeEquivalentTo(
            [
                "network.mode",
                "network.attachments",
                "dbusHostPath",
                "resources.requests.cpu",
                "resources.requests.memory",
                "resources.limits.cpu",
                "resources.limits.memory",
                "nodeSelector",
                "security.userNamespace",
                "security.appArmorProfile",
                "security.runAsUser",
                "security.runAsGroup",
                "security.fsGroup",
                "security.readOnlyRootFilesystem",
                "port.api.hostPort",
                "existingClaim.data",
                "volumeSize.data",
                "existingClaim.cache",
                "volumeSize.cache",
            ],
            "the projection is EXHAUSTIVE over site 1 ∪ site 2 — under any narrower reading the lockstep guard "
            + "is red on arrival for every workload, and narrowing that guard is not allowed");

        descriptors.Single(d => d.Name == "port.api.hostPort").ProviderApplicable.Should().Be(docker);
        descriptors.Single(d => d.Name == "security.userNamespace").ProviderApplicable.Should().Be(!docker);
        descriptors.Where(d => d.Name is not ("port.api.hostPort" or "security.userNamespace"))
            .Should().NotBeEmpty().And.OnlyContain(d => d.ProviderApplicable,
                "every other reserved name is synthesized at site 2 on every provider");

        descriptors.Single(d => d.Name == "network.mode").Type.Should().Be(WorkloadParameterType.Enum);
        descriptors.Single(d => d.Name == "network.attachments").Type
            .Should().Be(WorkloadParameterType.NetworkAttachment);
        descriptors.Single(d => d.Name == "port.api.hostPort").Type.Should().Be(WorkloadParameterType.Integer);
        descriptors.Single(d => d.Name == "dbusHostPath").Type.Should().Be(WorkloadParameterType.Text);
        descriptors.Single(d => d.Name == "security.appArmorProfile").Type.Should().Be(WorkloadParameterType.Text);
        descriptors.Single(d => d.Name == "resources.limits.memory").Type.Should().Be(WorkloadParameterType.Text);
        descriptors.Single(d => d.Name == "existingClaim.data").Type.Should().Be(WorkloadParameterType.Text);
    }

    [Fact]
    public async Task Consent_marks_only_the_network_and_placement_descriptors_renderable()
    {
        var svc = Build(ManifestJson(FullyReservedWorkloadJson()), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(
            RepoId, Version, parameters: null, provider: DockerProvider.Id);

        var descriptors = result.Workloads.Should().ContainSingle().Subject.ReservedParameters;

        descriptors.Where(d => d.Renderable).Select(d => d.Name).Should().BeEquivalentTo(
            [
                "network.mode", "network.attachments", "nodeSelector", "security.appArmorProfile",
                "security.runAsUser", "security.runAsGroup", "security.fsGroup", "security.readOnlyRootFilesystem",
            ],
            "placement, the AppArmor profile and the container's user, groups and read-only root joined the two "
            + "network names: a field the operator cannot see is a choice the author makes");

        foreach (var name in new[] { "resources.limits.memory", "port.api.hostPort", "existingClaim.data", "volumeSize.data" })
        {
            descriptors.Single(d => d.Name == name).Renderable.Should().BeFalse(
                $"{name} is projected for the lockstep guard and renders no control");
        }
    }

    [Fact]
    public async Task Consent_projects_NO_network_descriptor_for_a_workload_declaring_neither_hostNetwork_nor_a_slot()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(
            RepoId, Version, parameters: null, provider: KubernetesProvider.Id);

        var descriptors = result.Workloads.Should().ContainSingle().Subject.ReservedParameters;
        descriptors.Should().NotContain(d => d.Name == "network.mode");
        descriptors.Should().NotContain(d => d.Name == "network.attachments");
        descriptors.Where(d => d.Renderable).Select(d => d.Name).Should().BeEquivalentTo(
            [
                "nodeSelector", "security.userNamespace", "security.appArmorProfile",
                "security.runAsUser", "security.runAsGroup", "security.fsGroup", "security.readOnlyRootFilesystem",
            ],
            "placement, user namespace, the AppArmor profile and the container's user, groups and read-only root "
            + "join any applicable network controls for a plain workload");
    }

    [Fact]
    public async Task Consent_carries_the_mapped_author_default_and_the_three_enum_values_on_network_mode()
    {
        var hostNetworkOnly = WorkloadJson(
            id: "radio", imageRef: "ghcr.io/acme/radio", networkJson: """ "network": { "hostNetwork": true }, """);
        var svc = Build(ManifestJson(hostNetworkOnly), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(
            RepoId, Version, parameters: null, provider: KubernetesProvider.Id);

        var mode = result.Workloads.Should().ContainSingle().Subject.ReservedParameters
            .Should().ContainSingle(d => d.Name == "network.mode").Subject;

        mode.Renderable.Should().BeTrue("otherwise the operator can never reach operatorNetwork through the wizard");
        mode.Default.Should().Be("hostNetwork", "the author's declaration MAPPED — the same fallback site 2 uses");
        mode.EnumValues.Should().BeEquivalentTo(["cluster", "hostNetwork", "operatorNetwork"]);
        mode.Hint.Should().NotBeNullOrWhiteSpace();
        mode.ApplicableModes.Should().BeEquivalentTo(["cluster", "hostNetwork", "operatorNetwork"]);

        result.Workloads[0].ReservedParameters.Single(d => d.Name == "network.attachments").Default
            .Should().BeNull("a manifest declares an attachment SLOT, never an attachment VALUE");
    }

    [Fact]
    public async Task Consent_projects_applicableModes_on_network_mode_ONLY()
    {
        var svc = Build(ManifestJson(FullyReservedWorkloadJson()), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(
            RepoId, Version, parameters: null, provider: KubernetesProvider.Id);

        var descriptors = result.Workloads.Should().ContainSingle().Subject.ReservedParameters;
        descriptors.Where(d => d.ApplicableModes is not null).Select(d => d.Name)
            .Should().BeEquivalentTo(["network.mode"]);
    }


    [Fact]
    public async Task Consent_with_no_provider_applies_NO_provider_specific_reserved_name_set()
    {
        var svc = Build(ManifestJson(FullyReservedWorkloadJson()), pluginArtifactRegistryHost: "ghcr.io");

        var providerless = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);
        var kubernetes = await svc.GetConsentPreviewAsync(
            RepoId, Version, parameters: null, provider: KubernetesProvider.Id);

        providerless.Workloads.Should().ContainSingle().Subject.ReservedParameters
            .Should().NotContain(d => d.Name == "port.api.hostPort",
                "no provider-specific reserved name is projected without a provider");

        kubernetes.Workloads.Should().ContainSingle().Subject.ReservedParameters
            .Should().ContainSingle(d => d.Name == "port.api.hostPort")
            .Which.ProviderApplicable.Should().BeFalse(
                "on Kubernetes the name IS projected (site 1 has it unconditionally) but is not applicable at site 2");

        providerless.Workloads[0].ReservedParameters.Select(d => d.Name).Should().BeEquivalentTo(
            [
                "network.mode", "network.attachments", "dbusHostPath",
                "resources.requests.cpu", "resources.requests.memory",
                "resources.limits.cpu", "resources.limits.memory",
                "nodeSelector",
                "security.runAsUser", "security.runAsGroup", "security.fsGroup", "security.readOnlyRootFilesystem",
                "existingClaim.data", "volumeSize.data", "existingClaim.cache", "volumeSize.cache",
            ]);
    }

    [Fact]
    public async Task Consent_with_no_provider_carries_NO_applicableModes_and_is_NOT_a_blocked_result()
    {
        var svc = Build(ManifestJson(FullyReservedWorkloadJson()), pluginArtifactRegistryHost: "ghcr.io");

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, parameters: null);

        result.Ok.Should().BeTrue(
            "the method is documented fail-closed, so 'provider required' would block EVERY install at wizard step 1");
        result.Error.Should().BeNull();
        result.Provider.Should().BeNull("echoed as absent so a client can tell this apart from a Kubernetes answer");
        result.Workloads.Should().ContainSingle().Subject.ReservedParameters
            .Should().NotBeEmpty().And.OnlyContain(d => d.ApplicableModes == null,
                "a provider-computed list must never be fabricated on a provider-less call");
    }

    [Fact]
    public async Task Consent_with_no_provider_never_applies_the_Kubernetes_grammar_arm_the_removed_hard_code_did()
    {
        var svc = Build(
            ManifestJson(AttachableWorkloadJson()),
            pluginArtifactRegistryHost: "ghcr.io",
            enumeration: Enumeration("Macvlan_lan.x"));

        var result = await svc.GetConsentPreviewAsync(RepoId, Version, OperatorNetworkParameters("Macvlan_lan.x"));

        result.Ok.Should().BeTrue(
            "a provider-less consent preview applies only the universal encoding rule — were the provider defaulted to Kubernetes "
            + "this name would be refused and the whole preview is Blocked");
        result.Error.Should().BeNull();

        var onKubernetes = await svc.GetConsentPreviewAsync(
            RepoId, Version, OperatorNetworkParameters("Macvlan_lan.x"), provider: KubernetesProvider.Id);
        onKubernetes.Ok.Should().BeFalse(
            "the Kubernetes arm still refuses a name no NetworkAttachmentDefinition could ever carry");
    }

    [Fact]
    public async Task The_advisory_network_checks_are_exists_and_eligibility_only()
    {
        var registry = Substitute.For<IWorkloadProviderRegistry>();
        registry.Describe(Arg.Any<WorkloadProviderId>())
            .Returns(call => ShippedWorkloadProviders.Describe(call.Arg<WorkloadProviderId>()));
        var source = Substitute.For<INetworkAttachmentSource>();
        source.Provider.Returns(KubernetesProvider.Id);
        source.DescribeMissing(Arg.Any<string>())
            .Returns(call => $"No NetworkAttachmentDefinition named '{call.Arg<string>()}' is listed.");
        var svc = Build(
            ManifestJson(AttachableWorkloadJson()),
            pluginArtifactRegistryHost: "ghcr.io",
            enumeration: Enumeration("iot-macvlan"),
            evaluator: new Reeve.Workloads.Core.Network.NetworkAttachmentEvaluator(registry, [source]));

        var result = await svc.GetPreflightAsync(
            RepoId, Version, KubernetesProvider.Id, OperatorNetworkParameters("iot-macvlan"));

        result.Ok.Should().BeTrue();
        var checks = result.Workloads.Should().ContainSingle().Subject.Checks;
        checks.Should().Contain(c => c.Id == NetworkAttachmentCheckIds.Exists && c.Passed);
        var networkChecks = checks.Where(c => c.Id.StartsWith("network-attachment", StringComparison.Ordinal)).ToList();
        networkChecks.Select(c => c.Id).Should().BeSubsetOf(NetworkAttachmentCheckIds.All);
        checks.Select(c => c.Id).Should().NotContain(id =>
            id.Contains("route", StringComparison.OrdinalIgnoreCase)
            || id.Contains("probe", StringComparison.OrdinalIgnoreCase)
            || id.Contains("ipv6", StringComparison.OrdinalIgnoreCase));
        networkChecks.Should().NotContain(c =>
            c.Message.Contains("route", StringComparison.OrdinalIgnoreCase)
            || c.Message.Contains("IPv6", StringComparison.OrdinalIgnoreCase)
            || c.Message.Contains("selectable", StringComparison.OrdinalIgnoreCase));
        result.HasBlockingError.Should().BeFalse("an attachment that exists by name passes the advisory checks");
    }

    [Fact]
    public async Task Preflight_checks_the_slot_name_of_a_slot_only_operatorNetwork_install()
    {
        var evaluator = ScriptedEvaluator(ExistsAndEligibility());
        var svc = Build(
            ManifestJson(AttachableWorkloadJson()),
            pluginArtifactRegistryHost: "ghcr.io",
            enumeration: Enumeration("iot-macvlan"),
            evaluator: evaluator);

        var result = await svc.GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, new Dictionary<string, string?>
        {
            ["network.mode"] = "operatorNetwork",
            ["lan"] = "iot-macvlan",
        });

        result.Ok.Should().BeTrue();
        var request = evaluator.ReceivedCalls()
            .Select(call => call.GetArguments()[0])
            .OfType<NetworkAttachmentEvaluationRequest>()
            .Should().ContainSingle().Subject;
        request.Attachments.Select(attachment => attachment.Name).Should().Equal("iot-macvlan");
    }

    [Fact]
    public async Task Preflight_makes_NO_network_evaluation_at_all_for_a_non_operatorNetwork_install()
    {
        var evaluator = ScriptedEvaluator(ExistsAndEligibility());
        var enumeration = Enumeration("iot-macvlan");
        var svc = Build(
            ManifestJson(AttachableWorkloadJson()),
            pluginArtifactRegistryHost: "ghcr.io",
            enumeration: enumeration,
            evaluator: evaluator);

        var result = await svc.GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, new Dictionary<string, string?>
        {
            ["network.mode"] = "cluster",
            ["lan"] = "iot-macvlan",
        });

        result.Ok.Should().BeTrue();
        await evaluator.DidNotReceive().EvaluateAsync(
            Arg.Any<NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>());
        await enumeration.DidNotReceive().ListAsync(Arg.Any<CancellationToken>());

        result.Workloads.Should().ContainSingle().Subject.Checks
            .Should().NotContain(c => NetworkAttachmentCheckIds.All.Contains(c.Id),
                "an unattached install acquires no network check it never had");
    }

    [Fact]
    public async Task Preflight_creates_no_container_and_no_Job()
    {
        IWorkloadProvider? captured = null;
        var svc = Build(
            ManifestJson(AttachableWorkloadJson()),
            pluginArtifactRegistryHost: "ghcr.io",
            enumeration: Enumeration("iot-macvlan"),
            evaluator: ScriptedEvaluator(ExistsAndEligibility()),
            configureProvider: provider =>
            {
                captured = provider;
                provider.Provider.Returns(KubernetesProvider.Id);
                provider.PreflightAsync(Arg.Any<WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
                    .Returns(WorkloadPreflightResult.Ok());
                provider.ApplyAsync(
                        Arg.Any<WorkloadDesiredSpec>(),
                        Arg.Any<IProgress<WorkloadApplyProgress>?>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<bool>())
                    .Returns<WorkloadApplyResult>(_ => throw new Xunit.Sdk.XunitException(
                        "the advisory preview must never APPLY anything — it created a container/Job"));
            });

        var act = async () => await svc.GetPreflightAsync(
            RepoId, Version, KubernetesProvider.Id, OperatorNetworkParameters("iot-macvlan"));
        await act.Should().NotThrowAsync();

        captured!.ReceivedCalls().Select(c => c.GetMethodInfo().Name).Distinct()
            .Should().BeSubsetOf(
                ["get_Provider", "PreflightAsync"],
                "any other provider member is a side effect on a read-only, pre-consent endpoint");
    }

    [Fact]
    public async Task Preflight_degrades_rather_than_errors_when_the_advisory_evaluation_faults()
    {
        var evaluator = Substitute.For<INetworkAttachmentEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns<NetworkAttachmentEvaluation>(_ => throw new InvalidOperationException("evaluator fault (test)"));

        var enumeration = Substitute.For<INetworkAttachmentEnumerationService>();
        enumeration.ListAsync(Arg.Any<CancellationToken>())
            .Returns<WorkloadNetworkAttachmentListResponse>(_ => throw new InvalidOperationException("kube api (test)"));

        var svc = Build(
            ManifestJson(AttachableWorkloadJson()),
            pluginArtifactRegistryHost: "ghcr.io",
            enumeration: enumeration,
            evaluator: evaluator);

        var result = await svc.GetPreflightAsync(
            RepoId, Version, KubernetesProvider.Id, OperatorNetworkParameters("iot-macvlan"));

        result.Ok.Should().BeTrue("a read-only advisory surface degrades; it does not 500");
        result.Workloads.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wss://reeve.example.com")]
    [InlineData("ws://reeve.example.com")]
    [InlineData("wss://reeve-backend.reeve.svc.cluster.local")]
    public async Task Manual_preflight_leads_with_the_manual_gateway_checks_over_the_stored_url(string? url)
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            configureProvider: provider => provider.PreflightAsync(Arg.Any<WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
                .Returns(new WorkloadPreflightResult { Checks = [PreflightCheck.Pass("manual-note", "declared platforms", PreflightSeverity.Info)] }),
            effectiveProvider: ManualProvider.Id,
            gatewaySettings: GatewayRow(manualExternalGatewayUrl: url));

        var result = await svc.GetPreflightAsync(RepoId, Version, ManualProvider.Id, parameters: null);

        var expected = ManualGatewayPreflightChecks.For(url);
        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.Checks.Select(c => (c.Id, c.Severity, c.Passed, c.Message, c.FixSnippet)).Should().Equal(
            expected.Select(Row).Append(("manual-note", "info", true, "declared platforms", null)));
        wl.HasBlockingError.Should().Be(expected.Any(c => !c.Passed && c.Severity == PreflightSeverity.Error));
        result.HasBlockingError.Should().Be(wl.HasBlockingError);
    }

    [Fact]
    public async Task Manual_preflight_with_an_invalid_url_blocks_under_the_reference_url_check()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            effectiveProvider: ManualProvider.Id,
            gatewaySettings: GatewayRow(manualExternalGatewayUrl: null));

        var result = await svc.GetPreflightAsync(RepoId, Version, ManualProvider.Id, parameters: null);

        result.Workloads.Single().Checks.Should().Contain(c => c.Id == "external-gateway-url" && c.Severity == "error" && !c.Passed);
        result.HasBlockingError.Should().BeTrue();
        result.AllPassed.Should().BeFalse();
    }

    [Theory]
    [InlineData("ws://reeve-backend:8080", false)]
    [InlineData("ws://127.0.0.1:8080", false)]
    [InlineData("ws://127.0.0.1:8080", true)]
    [InlineData("http://reeve-backend:8080", false)]
    [InlineData("reeve-backend:8080", false)]
    public async Task Docker_preflight_appends_the_gateway_rows_for_the_resolved_url_and_the_spec_s_network(
        string url, bool hostNetwork)
    {
        var network = hostNetwork ? """ "network": { "hostNetwork": true }, """ : "";
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc", networkJson: network)), pluginArtifactRegistryHost: "ghcr.io",
            configureProvider: provider => provider.PreflightAsync(Arg.Any<WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
                .Returns(new WorkloadPreflightResult { Checks = [PreflightCheck.Pass("docker-daemon-reachable", "daemon up")] }),
            effectiveProvider: DockerProvider.Id,
            gatewaySettings: GatewayRow(dockerGatewayUrl: url));

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        var expected = DockerGatewayPreflightChecks.For(url, hostNetwork);
        var wl = result.Workloads.Should().ContainSingle().Subject;
        wl.Checks.Select(c => (c.Id, c.Severity, c.Passed, c.Message, c.FixSnippet)).Should().Equal(
            new[] { ("docker-daemon-reachable", "info", true, "daemon up", (string?)null) }.Concat(expected.Select(Row)));
        wl.HasBlockingError.Should().Be(expected.Any(c => !c.Passed && c.Severity == PreflightSeverity.Error));
    }

    [Fact]
    public async Task Docker_preflight_with_a_well_formed_url_carries_no_reachability_row()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            effectiveProvider: DockerProvider.Id,
            gatewaySettings: GatewayRow(dockerGatewayUrl: "wss://reeve.example.com"));

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        var checks = result.Workloads.Single().Checks;
        checks.Should().NotContain(c => c.Id.StartsWith("docker-gateway-reachable", StringComparison.Ordinal));
        checks.Should().ContainSingle(c => c.Id == "docker-gateway-url").Which.Passed.Should().BeTrue();
        result.HasBlockingError.Should().BeFalse();
    }

    [Fact]
    public async Task Docker_preflight_on_a_host_network_loopback_is_the_info_pass_and_no_warning()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc",
                networkJson: """ "network": { "hostNetwork": true }, """)), pluginArtifactRegistryHost: "ghcr.io",
            effectiveProvider: DockerProvider.Id,
            gatewaySettings: GatewayRow(dockerGatewayUrl: "ws://localhost:5000"));

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        var checks = result.Workloads.Single().Checks;
        checks.Should().ContainSingle(c => c.Id == "docker-gateway-reachable")
            .Which.Should().Match<WorkloadPreflightCheckDto>(c => c.Passed && c.Severity == "info");
        checks.Should().NotContain(c => c.Id == "docker-gateway-url-loopback");
        result.AllPassed.Should().BeTrue();
    }

    [Fact]
    public async Task Docker_preflight_passes_a_host_network_workload_on_the_published_port()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc",
                networkJson: """ "network": { "hostNetwork": true }, """)), pluginArtifactRegistryHost: "ghcr.io",
            effectiveProvider: DockerProvider.Id,
            gatewayEndpoint: new GatewayEndpointOptions { BackendPublishedPort = 9080 });

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        result.Workloads.Single().Checks.Should().ContainSingle(c => c.Id == "docker-gateway-reachable")
            .Which.Should().Match<WorkloadPreflightCheckDto>(c => c.Passed && c.Message.Contains("127.0.0.1:9080"));
        result.AllPassed.Should().BeTrue();
    }

    [Fact]
    public async Task Docker_preflight_falls_back_to_the_manual_url_as_the_reference_resolves_it()
    {
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            effectiveProvider: DockerProvider.Id,
            gatewaySettings: GatewayRow(manualExternalGatewayUrl: "ws://127.0.0.1:9000"));

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        result.Workloads.Single().Checks.Should().ContainSingle(c => c.Id == "docker-gateway-url-loopback")
            .Which.Message.Should().Contain("'ws://127.0.0.1:9000'");
    }

    [Fact]
    public async Task A_gateway_settings_read_fault_blocks_the_preview_rather_than_500()
    {
        var reader = Substitute.For<IWorkloadGatewaySettingsReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>())
            .Returns<GatewaySettingsRow>(_ => throw new InvalidOperationException("settings row unreadable (test)"));
        var svc = Build(ManifestJson(WorkloadJson(id: "svc", imageRef: "ghcr.io/acme/svc")), pluginArtifactRegistryHost: "ghcr.io",
            effectiveProvider: DockerProvider.Id,
            gatewaySettings: reader);

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        result.Ok.Should().BeFalse();
        result.Error.Should().Contain("settings row unreadable (test)");
    }

    [Fact]
    public async Task The_gateway_settings_are_read_once_for_all_workloads()
    {
        var gatewaySettings = GatewayRow(dockerGatewayUrl: "ws://reeve-backend:8080");
        var manifest = $$"""
            {
              "pluginTypeId": "{{PluginTypeId}}",
              "displayName": "Acme Z-Wave",
              "deployment": {
                "schemaVersion": 1,
                "workloads": [ {{WorkloadJson(id: "one", imageRef: "ghcr.io/acme/one")}}, {{WorkloadJson(id: "two", imageRef: "ghcr.io/acme/two")}} ]
              }
            }
            """;
        var svc = Build(manifest, pluginArtifactRegistryHost: "ghcr.io", effectiveProvider: DockerProvider.Id, gatewaySettings: gatewaySettings);

        var result = await svc.GetPreflightAsync(RepoId, Version, DockerProvider.Id, parameters: null);

        result.Workloads.Should().HaveCount(2).And.AllSatisfy(w => w.Checks.Should().Contain(c => c.Id == "docker-gateway-url"));
        await gatewaySettings.Received(1).ReadAsync(Arg.Any<CancellationToken>());
    }

    private static (string Id, string Severity, bool Passed, string Message, string? FixSnippet) Row(PreflightCheck check)
        => (check.Id, check.Severity.ToString().ToLowerInvariant(), check.Passed, check.Message, check.FixSnippet);

    private static IWorkloadGatewaySettingsReader GatewayRow(
        string? manualExternalGatewayUrl = null, string? dockerGatewayUrl = null)
        => GatewaySettingsDoubles.Reader(manualExternalGatewayUrl, dockerGatewayUrl);


    private static INetworkAttachmentEvaluator ScriptedEvaluator(NetworkAttachmentEvaluation evaluation)
    {
        var evaluator = Substitute.For<INetworkAttachmentEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(evaluation);
        return evaluator;
    }

    private static NetworkAttachmentEvaluation ExistsAndEligibility() => new()
    {
        Checks =
        [
            PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "the NetworkAttachmentDefinition is listed"),
            PreflightCheck.Pass(NetworkAttachmentCheckIds.NodeEligibility, "a node-eligibility selector is present"),
        ],
    };


    private static string FullyReservedWorkloadJson() => WorkloadJson(
        id: "radio",
        imageRef: "ghcr.io/acme/radio",
        privilegesJson: """ "privileges": { "hostDbus": true }, """,
        networkJson: """
            "network": {
              "attachments": [ { "parameter": "lan" } ],
              "ports": [ { "name": "api", "port": 8080, "protocol": "tcp" } ]
            },
            """,
        parametersJson: """ "parameters": [ { "name": "lan", "type": "networkAttachment" } ], """,
        volumesJson: """
            "volumes": [
              { "id": "data", "mountPath": "/data", "size": "1Gi", "criticality": "critical" },
              { "id": "cache", "mountPath": "/cache", "size": "1Gi", "criticality": "cache" }
            ],
            """);


    private static string AttachableWorkloadJson() => WorkloadJson(
        id: "radio",
        imageRef: "ghcr.io/acme/radio",
        networkJson: """ "network": { "attachments": [ { "parameter": "lan" } ] }, """,
        parametersJson: """ "parameters": [ { "name": "lan", "type": "networkAttachment" } ], """);

    private static Dictionary<string, string?> OperatorNetworkParameters(string attachments) => new()
    {
        ["network.mode"] = "operatorNetwork",
        ["network.attachments"] = attachments,
    };

    private static INetworkAttachmentEnumerationService Enumeration(params string[] names)
    {
        var enumeration = Substitute.For<INetworkAttachmentEnumerationService>();
        enumeration.ListAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadNetworkAttachmentListResponse
        {
            Provider = KubernetesProvider.Id,
            Items = [.. names.Select(name => new WorkloadNetworkAttachmentDto { Name = name })],
        });
        return enumeration;
    }


    private static WorkloadInstallPreviewService Build(
        string? manifestJson,
        string? pluginArtifactRegistryHost,
        Action<IWorkloadProvider>? configureProvider = null,
        bool registerProvider = true,
        INetworkAttachmentEnumerationService? enumeration = null,
        INetworkAttachmentEvaluator? evaluator = null,
        WorkloadProviderId? effectiveProvider = null,
        IWorkloadGatewaySettingsReader? gatewaySettings = null,
        GatewayEndpointOptions? gatewayEndpoint = null,
        ProductImageOptions? productImages = null)
    {
        var source = Substitute.For<IWorkloadReleaseManifestSource>();
        source.TryGetAsync(RepoId, Version, Arg.Any<CancellationToken>())
            .Returns(manifestJson is null
                ? (WorkloadReleaseManifest?)null
                : new WorkloadReleaseManifest { ManifestJson = manifestJson, PluginArtifactRegistryHost = pluginArtifactRegistryHost });

        var settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = effectiveProvider ?? KubernetesProvider.Id,
            AutoDetected = true,
            Providers = [],
        });

        var registry = Substitute.For<IWorkloadProviderRegistry>();
        registry.Describe(Arg.Any<WorkloadProviderId>())
            .Returns(call => ShippedWorkloadProviders.Describe(call.Arg<WorkloadProviderId>()));
        var provider = Substitute.For<IWorkloadProvider>();
        provider.Provider.Returns(KubernetesProvider.Id);
        provider.PreflightAsync(Arg.Any<WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadPreflightResult.Ok());
        configureProvider?.Invoke(provider);
        if (registerProvider)
        {
            registry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns(provider);
        }
        else
        {
            registry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        }

        var enumerationService = enumeration ?? Substitute.For<INetworkAttachmentEnumerationService>();
        if (enumeration is null)
        {
            enumerationService.ListAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadNetworkAttachmentListResponse
            {
                Provider = KubernetesProvider.Id,
                Items = [],
            });
        }

        var evaluatorService = evaluator ?? Substitute.For<INetworkAttachmentEvaluator>();
        if (evaluator is null)
        {
            evaluatorService.EvaluateAsync(Arg.Any<NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
                .Returns(NetworkAttachmentEvaluation.NotEvaluated);
        }

        return new WorkloadInstallPreviewService(source, settings, registry, new WorkloadResourceNamerRegistry([DockerResourceNamer.Instance]), enumerationService, evaluatorService, Options.Create(new Reeve.Infrastructure.Configuration.TlsOptions()), gatewaySettings ?? GatewayRow(), new GatewayBaseUrlBuilder(Options.Create(gatewayEndpoint ?? new GatewayEndpointOptions()), () => null), NullLogger<WorkloadInstallPreviewService>.Instance, Options.Create(productImages ?? new ProductImageOptions()));
    }


    private static string ManifestJson(string workloadJson) => $$"""
        {
          "pluginTypeId": "{{PluginTypeId}}",
          "displayName": "Acme Z-Wave",
          "deployment": {
            "schemaVersion": 1,
            "workloads": [ {{workloadJson}} ]
          }
        }
        """;

    private static string WorkloadJson(
        string id,
        string imageRef,
        string? displayName = null,
        string? description = null,
        string privilegesJson = "",
        string networkJson = "",
        string parametersJson = "",
        string volumesJson = "",
        string unsupportedPodPatchJson = "")
    {
        var patchClause = string.IsNullOrEmpty(unsupportedPodPatchJson) ? "" : unsupportedPodPatchJson.TrimEnd() + ",";
        var descriptionClause = description is null ? "" : $"\"description\": \"{description}\",";
        return $$"""
            {
              "id": "{{id}}",
              "displayName": "{{displayName ?? id}}",
              {{descriptionClause}}
              "image": { "ref": "{{imageRef}}", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000", "platforms": ["linux/amd64"] },
              "kind": "service",
              {{privilegesJson}}
              {{networkJson}}
              {{parametersJson}}
              {{volumesJson}}
              {{patchClause}}
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
            """;
    }
}
