using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DemoWorkloadPreflightTests
{
    private static readonly WorkloadProviderId Kubernetes = WorkloadProviderId.Parse("kubernetes");

    [Fact]
    public void A_missing_storage_class_blocks_with_the_providers_reason_and_fix()
    {
        var blocker = DemoWorkloadPreflight.Judge(Preview(
            Check("storageclass-missing", "warning",
                "StorageClass '(cluster default: none marked)' not found on the cluster — the PVC will stay Pending until a matching class exists.",
                "mark a cluster default StorageClass"),
            Check("storageclass-topology", "info", "No volume's StorageClass exists on the cluster, so volume topology binding could not be evaluated.")),
            configuredStorageClass: null);

        blocker.Should().Contain("not found on the cluster").And.Contain("mark a cluster default StorageClass");
    }

    [Fact]
    public void A_missing_storage_class_blocks_whatever_its_wording()
    {
        DemoWorkloadPreflight.Judge(Preview(
            Check("storageclass-missing", "warning", "No StorageClass named 'fast' exists; volumes will not provision."),
            Passed("storageclass-topology")), configuredStorageClass: "fast")
            .Should().Be("No StorageClass named 'fast' exists; volumes will not provision.");
    }

    [Fact]
    public void A_topology_bound_storage_class_that_exists_does_not_block()
    {
        DemoWorkloadPreflight.Judge(Preview(
            Passed("storageclass-missing"),
            Check("storageclass-topology", "warning",
                "StorageClass 'local-path' is topology-bound (WaitForFirstConsumer/local-path); the PVC will pin to the node where the pod first schedules.")),
            configuredStorageClass: null)
            .Should().BeNull();
    }

    [Fact]
    public void A_topology_finding_without_a_missing_class_verdict_blocks_unless_a_class_is_configured()
    {
        var preview = Preview(Check("storageclass-topology", "warning", "StorageClass 'local-path' is topology-bound."));

        DemoWorkloadPreflight.Judge(preview, configuredStorageClass: null).Should().Be(DemoWorkloadPreflight.UnansweredStorageClass);
        DemoWorkloadPreflight.Judge(preview, configuredStorageClass: "longhorn").Should().BeNull();
    }

    [Fact]
    public void A_workload_without_volumes_has_no_storage_class_question()
    {
        DemoWorkloadPreflight.Judge(Preview(Passed("api-reachable")), configuredStorageClass: null).Should().BeNull();
    }

    [Fact]
    public void A_failing_error_check_blocks()
    {
        DemoWorkloadPreflight.Judge(Preview(Check("api-reachable", "error", "Cannot reach the Kubernetes API server.")), configuredStorageClass: null)
            .Should().Be("Cannot reach the Kubernetes API server.");
    }

    [Fact]
    public void An_unreadable_class_list_blocks_when_no_class_is_configured()
    {
        DemoWorkloadPreflight.Judge(Preview(UnreadableClassList()), configuredStorageClass: null)
            .Should().Be(DemoWorkloadPreflight.UnverifiableStorageClass);
    }

    [Fact]
    public void An_unreadable_class_list_does_not_block_a_class_the_operator_configured()
    {
        DemoWorkloadPreflight.Judge(Preview(UnreadableClassList()), configuredStorageClass: "longhorn")
            .Should().BeNull();
    }

    [Fact]
    public void Another_inconclusive_check_does_not_block()
    {
        DemoWorkloadPreflight.Judge(Preview(Check("psa-enforcement", "info", "Namespace Pod Security Admission level unknown.")), configuredStorageClass: null)
            .Should().BeNull();
    }

    [Fact]
    public void A_preview_that_could_not_run_blocks_with_its_error()
    {
        DemoWorkloadPreflight.Judge(WorkloadPreflightPreviewResponse.Blocked(Kubernetes, "No runtime provider is available."), configuredStorageClass: null)
            .Should().Be("No runtime provider is available.");
    }

    private static WorkloadPreflightCheckDto Check(string id, string severity, string message, string? fix = null) => new()
    {
        Id = id,
        Severity = severity,
        Passed = false,
        Message = message,
        FixSnippet = fix,
    };

    private static WorkloadPreflightCheckDto Passed(string id) => new()
    {
        Id = id,
        Severity = "info",
        Passed = true,
        Message = "Passed.",
    };

    private static WorkloadPreflightCheckDto[] UnreadableClassList() =>
    [
        Check("storageclass-missing", "info", "Cluster StorageClasses could not be read — whether the volumes' StorageClasses exist is unknown."),
        Check("storageclass-topology", "info", "Cluster StorageClasses could not be read — volume topology binding unknown."),
    ];

    private static WorkloadPreflightPreviewResponse Preview(params WorkloadPreflightCheckDto[] checks) => new()
    {
        Ok = true,
        Provider = Kubernetes,
        Workloads = [new WorkloadPreflightProjection { WorkloadId = "simulator", Checks = checks }],
    };
}
