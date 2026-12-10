using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Network;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceReservedParameterReseedTests
{
    private const string ModeKey = Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkModeParameter;
    private const string AttachmentsKey = Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter;
    [Fact]
    public void Network_reseed_returns_submitted_when_stored_workloads_disagree_and_skips_missing_posture()
    {
        var deployment = DeploymentWith(
            ReservingWorkload("first"),
            ReservingWorkload("unconfigured"),
            ReservingWorkload("second"));
        var submitted = new Dictionary<string, string?> { ["other"] = "kept" };
        var stored = new (string WorkloadId, IReadOnlyDictionary<string, string?> Stored)[]
        {
            ("first", new Dictionary<string, string?> { [ModeKey] = "operatorNetwork", [AttachmentsKey] = "lan-a" }),
            ("unconfigured", new Dictionary<string, string?>()),
            ("second", new Dictionary<string, string?> { [ModeKey] = "operatorNetwork", [AttachmentsKey] = "lan-b" }),
        };

        var result = WorkloadDeploymentParameters.ReseedOmittedReservedNetworkParameters(
            deployment, stored, submitted, NullLogger.Instance);

        result.Should().BeSameAs(submitted);
    }

    [Fact]
    public void Network_reseed_uses_agreed_posture_when_a_workload_has_no_stored_posture()
    {
        var submitted = new Dictionary<string, string?> { ["other"] = "kept" };
        var deployment = DeploymentWith(
            ReservingWorkload("first"),
            ReservingWorkload("unconfigured"),
            ReservingWorkload("second"));
        var stored = new (string WorkloadId, IReadOnlyDictionary<string, string?> Stored)[]
        {
            ("first", new Dictionary<string, string?> { [ModeKey] = "operatorNetwork", [AttachmentsKey] = "lan-a" }),
            ("unconfigured", new Dictionary<string, string?>()),
            ("second", new Dictionary<string, string?> { [ModeKey] = "operatorNetwork", [AttachmentsKey] = "lan-a" }),
        };

        var result = WorkloadDeploymentParameters.ReseedOmittedReservedNetworkParameters(
            deployment, stored, submitted, NullLogger.Instance);

        result.Should().ContainKey(ModeKey).WhoseValue.Should().Be("operatorNetwork");
        result.Should().ContainKey(AttachmentsKey).WhoseValue.Should().Be("lan-a");
    }

    private static DeploymentManifest DeploymentWith(params WorkloadManifest[] workloads)
        => new() { SchemaVersion = 1, Workloads = workloads };

    private static WorkloadManifest ReservingWorkload(string id)
        => new()
        {
            Id = id,
            DisplayName = id,
            Image = new WorkloadImage { Ref = "registry.example/" + id, Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.SingleNode,
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            Network = new WorkloadNetwork { HostNetwork = true },
        };
}
