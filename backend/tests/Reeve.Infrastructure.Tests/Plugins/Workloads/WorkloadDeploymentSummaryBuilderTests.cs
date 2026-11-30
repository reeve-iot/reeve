using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadDeploymentSummaryBuilderTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    private const string Digest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private static DeploymentManifest Parse(string deploymentJson)
    {
        using var doc = JsonDocument.Parse(deploymentJson);
        var model = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);
        errors.Should().BeEmpty("the fixture must be a structurally-valid deployment section");
        return model!;
    }

    private static string Workload(string id, string kind, string extraJson = "")
    {
        var tail = extraJson.Length > 0 ? ",\n          " + extraJson : "";
        return "{\n" +
               "          \"id\": \"" + id + "\",\n" +
               "          \"displayName\": \"" + id + "\",\n" +
               "          \"image\": { \"ref\": \"registry.example.com/reeve/" + id + "\", \"digest\": \"" + Digest + "\" },\n" +
               "          \"kind\": \"" + kind + "\",\n" +
               "          \"health\": { \"mode\": \"adapter-session\" }" + tail + "\n" +
               "        }";
    }

    private static string Deployment(params string[] workloads)
        => "{ \"schemaVersion\": 1, \"workloads\": [ " + string.Join(",", workloads) + " ] }";

    [Fact]
    public void Null_manifest_yields_null_summary()
        => WorkloadDeploymentSummaryBuilder.Build(null).Should().BeNull();

    [Fact]
    public void Full_privilege_profile_is_flattened_deduped_and_sorted()
    {
        var json = Deployment(
            Workload("adapter", "single-node",
                "\"network\": { \"hostNetwork\": true, \"mdns\": true }," +
                "\"privileges\": { \"capabilities\": [\"NET_ADMIN\", \"SYS_ADMIN\"], \"runAsRoot\": true, \"hostDbus\": true, \"devices\": [ { \"parameter\": \"serialPort\" } ] }," +
                "\"parameters\": [ { \"name\": \"serialPort\", \"type\": \"devicePath\", \"default\": \"/dev/ttyUSB0\" } ]"),
            Workload("coordinator", "per-node",
                "\"privileges\": { \"capabilities\": [\"NET_ADMIN\"], \"tunDevice\": true, \"privileged\": true, \"nodeLocalState\": { \"subdir\": \"keys\", \"criticality\": \"critical\" } }"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary.Should().NotBeNull();
        summary!.HasDeployment.Should().BeTrue();
        summary.WorkloadKinds.Should().Equal("per-node", "single-node");
        summary.Privileges.Should().Equal(
            "capability:NET_ADMIN",
            "capability:SYS_ADMIN",
            "devicePath",
            "hostDbus",
            "hostNetwork",
            "mdns",
            "nodeLocalState",
            "privileged",
            "runAsRoot",
            "tunDevice");
        summary.HasUnsupportedPodPatch.Should().BeFalse();
        summary.CrossRegistry.Should().BeNull("cross-registry is indeterminate at this layer");
    }

    [Fact]
    public void Kinds_are_sorted_and_deduplicated()
    {
        var json = Deployment(
            Workload("a", "service"),
            Workload("b", "single-node"),
            Workload("c", "single-node"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.WorkloadKinds.Should().Equal("service", "single-node");
        summary.Privileges.Should().BeEmpty("no privilege escalation declared");
    }

    [Fact]
    public void ScanPerNode_kind_wire_spelled_scan_per_node()
    {
        var json = Deployment(
            Workload("a", "service"),
            Workload("d", "scan-per-node"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.WorkloadKinds.Should().Equal("scan-per-node", "service");
    }

    [Fact]
    public void UnsupportedPodPatch_with_ops_raises_the_flag()
    {
        var json = Deployment(
            Workload("a", "service",
                "\"unsupportedPodPatch\": [ { \"op\": \"add\", \"path\": \"/spec/hostPID\", \"value\": true } ]"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.HasUnsupportedPodPatch.Should().BeTrue();
    }

    [Fact]
    public void Empty_unsupportedPodPatch_array_does_not_raise_the_flag()
    {
        var json = Deployment(Workload("a", "service", "\"unsupportedPodPatch\": []"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.HasUnsupportedPodPatch.Should().BeFalse("an empty patch array is declared-but-no-op");
    }

    private const string DataVolume = "\"volumes\": [ { \"id\": \"data\", \"mountPath\": \"/data\", \"size\": \"64Mi\", \"criticality\": \"cache\" } ]";

    [Fact]
    public void An_fsGroup_only_workload_lists_fsGroup()
    {
        var json = Deployment(
            Workload("a", "service", DataVolume + ", \"privileges\": { \"fsGroup\": 4242 }"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.Privileges.Should().Equal("fsGroup");
    }

    [Fact]
    public void A_backend_REST_caller_lists_callsBackendRest()
    {
        var json = Deployment(
            Workload("a", "service", "\"privileges\": { \"callsBackendRest\": true }"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.Privileges.Should().Equal("callsBackendRest");
    }

    [Fact]
    public void A_device_that_joins_its_group_lists_deviceGroup_beside_the_device()
    {
        var json = Deployment(
            Workload("a", "single-node",
                "\"privileges\": { \"devices\": [ { \"parameter\": \"gpu\", \"group\": \"auto\" } ] }," +
                "\"parameters\": [ { \"name\": \"gpu\", \"type\": \"devicePath\", \"default\": \"/dev/dri/renderD128\" } ]"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.Privileges.Should().Equal("deviceGroup", "devicePath");
    }

    [Fact]
    public void A_device_that_does_not_join_its_group_lists_no_deviceGroup()
    {
        var json = Deployment(
            Workload("a", "single-node",
                "\"privileges\": { \"devices\": [ { \"parameter\": \"serialPort\" } ] }," +
                "\"parameters\": [ { \"name\": \"serialPort\", \"type\": \"devicePath\", \"default\": \"/dev/ttyUSB0\" } ]"));

        var summary = WorkloadDeploymentSummaryBuilder.Build(Parse(json));

        summary!.Privileges.Should().Equal("devicePath");
    }

    private static WorkloadManifest WithNetwork(WorkloadNetwork network) => new()
    {
        Id = "w",
        DisplayName = "w",
        Image = new WorkloadImage { Ref = "registry.example.com/acme/img", Digest = Digest },
        Kind = WorkloadKind.Service,
        Network = network,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    [Fact]
    public void A_workload_that_requires_ipv6_lists_ipv6Required()
    {
        var summary = WorkloadDeploymentSummaryBuilder.Build(
            new DeploymentManifest { SchemaVersion = 1, Workloads = [WithNetwork(new WorkloadNetwork { Ipv6Required = true })] });

        summary!.Privileges.Should().Equal("ipv6Required");
    }

    [Fact]
    public void A_workload_that_declares_only_a_network_attachment_is_not_shown_as_asking_for_nothing()
    {
        var network = new WorkloadNetwork { Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "net" }] };

        var summary = WorkloadDeploymentSummaryBuilder.Build(
            new DeploymentManifest { SchemaVersion = 1, Workloads = [WithNetwork(network)] });

        summary!.Privileges.Should().Equal("networkAttachment");
    }
}
