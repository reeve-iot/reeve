using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginWorkloadConsentJoinTests
{
    private const string PluginTypeId = "acme.zwave";
    private const string Version = "2.0.0";
    private static readonly DateTimeOffset At = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Target = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid SiblingB = new("00000000-0000-0000-0000-000000000002");
    private static readonly Guid SiblingC = new("00000000-0000-0000-0000-000000000003");

    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadRequirementsService requirements = Substitute.For<IWorkloadRequirementsService>();

    public static TheoryData<string> BooleanFields =>
        new() { "HostNetwork", "Mdns", "Ipv6Required", "Privileged", "RunAsRoot", "HostDbus", "TunDevice", "JoinsDeviceGroups", "CallsBackendRest" };

    [Theory]
    [MemberData(nameof(BooleanFields))]
    public void A_boolean_requirement_either_side_holds_is_held_by_the_join(string field)
    {
        var raised = Raise(Requirement(), field);

        var onRight = TypeWorkloadRequirementsJoin.Join(Requirement(), raised);
        var onLeft = TypeWorkloadRequirementsJoin.Join(raised, Requirement());

        onRight.Should().NotBeNull();
        onLeft.Should().NotBeNull();
        Read(onRight!, field).Should().BeTrue("{0} raised only on the right must survive the join", field);
        Read(onLeft!, field).Should().BeTrue("{0} raised only on the left must survive the join", field);
    }

    [Fact]
    public void Capability_and_path_sets_are_unioned_including_host_paths()
    {
        var left = Requirement() with
        {
            Capabilities = Set("NET_RAW"), DevicePaths = Set("/dev/a"), DbusPaths = Set("/run/a"), HostPaths = Set("/sys/a"),
        };
        var right = Requirement() with
        {
            Capabilities = Set("NET_ADMIN"), DevicePaths = Set("/dev/b"), DbusPaths = Set("/run/b"), HostPaths = Set("/sys/b"),
        };

        var joined = TypeWorkloadRequirementsJoin.Join(left, right)!;

        joined.Capabilities.Should().BeEquivalentTo("NET_RAW", "NET_ADMIN");
        joined.DevicePaths.Should().BeEquivalentTo("/dev/a", "/dev/b");
        joined.DbusPaths.Should().BeEquivalentTo("/run/a", "/run/b");
        joined.HostPaths.Should().BeEquivalentTo("/sys/a", "/sys/b");
    }

    [Fact]
    public void A_non_cluster_network_mode_wins_over_cluster()
    {
        var operatorNetwork = Requirement() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork };

        TypeWorkloadRequirementsJoin.Join(Requirement(), operatorNetwork)!.NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
        TypeWorkloadRequirementsJoin.Join(operatorNetwork, Requirement())!.NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
    }

    [Fact]
    public void Node_local_state_present_on_one_side_only_or_equal_on_both_is_kept()
    {
        var state = new NodeLocalStateRequirement { Criticality = VolumeCriticality.Recoverable };
        var withState = Requirement() with { NodeLocalState = state };

        TypeWorkloadRequirementsJoin.Join(Requirement(), withState)!.NodeLocalState.Should().Be(state);
        TypeWorkloadRequirementsJoin.Join(withState, Requirement())!.NodeLocalState.Should().Be(state);
        TypeWorkloadRequirementsJoin.Join(withState, withState with { NodeLocalState = new NodeLocalStateRequirement { Criticality = VolumeCriticality.Recoverable } })!
            .NodeLocalState.Should().Be(state);
    }

    [Fact]
    public void Node_local_state_that_differs_on_both_sides_cannot_be_joined()
    {
        var cache = Requirement() with { NodeLocalState = new NodeLocalStateRequirement { Criticality = VolumeCriticality.Cache } };
        var critical = Requirement() with { NodeLocalState = new NodeLocalStateRequirement { Criticality = VolumeCriticality.Critical } };

        TypeWorkloadRequirementsJoin.Join(cache, critical).Should().BeNull();
        TypeWorkloadRequirementsJoin.Join(critical, cache).Should().BeNull();
    }

    [Fact]
    public void Incompatible_requirement_kinds_or_non_cluster_modes_cannot_be_joined()
    {
        var left = Requirement() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork };
        var otherMode = Requirement() with { NetworkMode = WorkloadNetworkMode.HostNetwork };

        TypeWorkloadRequirementsJoin.Join(left, otherMode).Should().BeNull();
        TypeWorkloadRequirementsJoin.Join(left, Requirement() with { Kind = WorkloadKind.SingleNode }).Should().BeNull();
    }

    [Fact]
    public void A_differing_pod_patch_or_volume_shape_cannot_be_joined()
    {
        TypeWorkloadRequirementsJoin.Join(Requirement() with { UnsupportedPodPatchDigest = "a" }, Requirement() with { UnsupportedPodPatchDigest = "b" })
            .Should().BeNull();
        TypeWorkloadRequirementsJoin.Join(
                Requirement() with { Volumes = [new VolumeRequirement { Id = "v", Size = "1Gi", Criticality = VolumeCriticality.Cache }] },
                Requirement() with { Volumes = [new VolumeRequirement { Id = "v", Size = "2Gi", Criticality = VolumeCriticality.Cache }] })
            .Should().BeNull();
    }

    [Fact]
    public async Task A_sibling_with_workloads_is_joined_into_the_targets_requirements()
    {
        SiblingHasRows(SiblingB, "w");
        SiblingReads(SiblingB, ("w", Requirement() with { Privileged = true }), ("extra", Requirement()));

        var result = await ReadAsync([Target, SiblingB], ("w", Requirement()));

        result["w"].Privileged.Should().BeTrue();
        result.Keys.Should().BeEquivalentTo("w", "extra");
    }

    [Fact]
    public async Task The_target_and_an_instance_without_workload_rows_are_not_read()
    {
        SiblingHasNoRows(SiblingB);

        var result = await ReadAsync([Target, SiblingB], ("w", Requirement()));

        result.Keys.Should().Equal("w");
        await requirements.DidNotReceiveWithAnyArgs().ForUpdateAsync(default, default!, default, default, default);
    }

    [Fact]
    public async Task A_workload_that_cannot_be_joined_is_left_unrecorded_and_a_later_sibling_cannot_bring_it_back()
    {
        SiblingHasRows(SiblingB, "w");
        SiblingReads(SiblingB, ("w", Requirement() with { Kind = WorkloadKind.SingleNode }));
        SiblingHasRows(SiblingC, "w");
        SiblingReads(SiblingC, ("w", Requirement()));

        var result = await ReadAsync([Target, SiblingB, SiblingC], ("w", Requirement()), ("other", Requirement() with { Mdns = true }));

        result.Keys.Should().Equal("other");
        result["other"].Mdns.Should().BeTrue();
    }

    [Fact]
    public async Task A_sibling_that_cannot_be_read_leaves_only_its_workloads_unrecorded()
    {
        SiblingHasRows(SiblingB, "w");
        requirements.ForUpdateAsync(SiblingB, Version, null, null, Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.NotFound("nothing at 2.0.0 (test)"));
        SiblingHasRows(SiblingC, "w", "c-only");
        SiblingReads(SiblingC, ("w", Requirement()), ("c-only", Requirement()));

        var result = await ReadAsync([Target, SiblingB, SiblingC], ("w", Requirement()), ("target-only", Requirement() with { Privileged = true }));

        result.Keys.Should().BeEquivalentTo(new[] { "target-only", "c-only" }, "the target's own workloads are still recorded");
        result["target-only"].Privileged.Should().BeTrue();
    }

    private Task<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>> ReadAsync(
        IReadOnlyList<Guid> ids, params (string Id, WorkloadPrivilegeRequirements Requirements)[] target)
        => TypeWorkloadRequirementsJoin.ReadAsync(ids, Target, PluginTypeId, Version,
            target.ToDictionary(e => e.Id, e => e.Requirements, StringComparer.Ordinal),
            rows, requirements, NullLogger.Instance, default);

    private void SiblingHasRows(Guid instanceId, params string[] workloadIds)
        => rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
            [.. workloadIds.Select(id => WorkloadInstance.Create(Guid.NewGuid(), instanceId, PluginTypeId, id, At))]));

    private void SiblingHasNoRows(Guid instanceId)
        => rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));

    private void SiblingReads(Guid instanceId, params (string Id, WorkloadPrivilegeRequirements Requirements)[] after)
        => requirements.ForUpdateAsync(instanceId, Version, null, null, Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = after.ToDictionary(e => e.Id, e => e.Requirements, StringComparer.Ordinal),
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = "fp",
            }));

    [Fact]
    public void A_sibling_the_recorded_consent_covers_is_joined_and_one_it_does_not_cover_is_left_out()
    {
        var recorded = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB0", "/dev/ttyUSB2") }));
        var candidate = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB1") }));

        var joined = Reeve.Infrastructure.Workloads.Consent.SiblingConsentJoin.Join(candidate, recorded,
            [("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB2") }),
             ("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB9") })],
            [], NullLogger.Instance);

        joined["controller"].DevicePaths.Should().BeEquivalentTo("/dev/ttyUSB1", "/dev/ttyUSB2");
    }

    [Fact]
    public void A_sibling_whose_requirements_cannot_be_joined_leaves_the_candidate_as_recorded()
    {
        var sibling = Requirement() with { Kind = WorkloadKind.SingleNode, DevicePaths = Set("/dev/ttyUSB2") };
        var recorded = Workloads(("controller", sibling));
        var candidate = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB1") }));

        var joined = Reeve.Infrastructure.Workloads.Consent.SiblingConsentJoin.Join(candidate, recorded, [("controller", sibling)], [], NullLogger.Instance);

        joined["controller"].Should().BeSameAs(candidate["controller"]);
    }

    [Fact]
    public void A_sibling_whose_requirements_cannot_be_read_keeps_the_consent_already_recorded()
    {
        var recorded = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB0", "/dev/ttyUSB2") }));
        var candidate = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB1") }));

        var joined = Reeve.Infrastructure.Workloads.Consent.SiblingConsentJoin.Join(candidate, recorded, [], ["controller"], NullLogger.Instance);

        joined["controller"].DevicePaths.Should().BeEquivalentTo("/dev/ttyUSB0", "/dev/ttyUSB1", "/dev/ttyUSB2");
    }

    [Fact]
    public async Task Recording_for_one_instance_reads_its_siblings_and_keeps_the_consent_of_one_it_cannot_read()
    {
        var recorded = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB0", "/dev/ttyUSB2", "/dev/ttyUSB3") }));
        var candidate = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB1") }));
        var readable = WorkloadInstance.Create(Guid.NewGuid(), SiblingB, PluginTypeId, "controller", At);
        var unreadable = WorkloadInstance.Create(Guid.NewGuid(), SiblingC, PluginTypeId, "controller", At);
        rows.ListByPluginInstanceAsync(SiblingB, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([readable]));
        rows.ListByPluginInstanceAsync(SiblingC, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([unreadable]));
        requirements.ForParameterEditAsync(readable.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = Workloads(("controller", Requirement() with { DevicePaths = Set("/dev/ttyUSB2") })),
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = "fp",
            }));
        requirements.ForParameterEditAsync(unreadable.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.NotFound("unreadable (test)"));

        var onlyReadable = await Reeve.Infrastructure.Workloads.Consent.SiblingConsentJoin.RecordableAsync(
            candidate, recorded, [SiblingB], rows, requirements, NullLogger.Instance, default);
        var withUnreadable = await Reeve.Infrastructure.Workloads.Consent.SiblingConsentJoin.RecordableAsync(
            candidate, recorded, [SiblingB, SiblingC], rows, requirements, NullLogger.Instance, default);

        onlyReadable["controller"].DevicePaths.Should().BeEquivalentTo("/dev/ttyUSB1", "/dev/ttyUSB2");
        withUnreadable["controller"].DevicePaths.Should().BeEquivalentTo("/dev/ttyUSB0", "/dev/ttyUSB1", "/dev/ttyUSB2", "/dev/ttyUSB3");
    }

    private static IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> Workloads(
        params (string Id, WorkloadPrivilegeRequirements Requirements)[] entries)
        => entries.ToDictionary(entry => entry.Id, entry => entry.Requirements, StringComparer.Ordinal);

    private static IReadOnlySet<string> Set(params string[] values) => new HashSet<string>(values, StringComparer.Ordinal);

    private static WorkloadPrivilegeRequirements Raise(WorkloadPrivilegeRequirements value, string field) => field switch
    {
        "HostNetwork" => value with { HostNetwork = true },
        "Mdns" => value with { Mdns = true },
        "Ipv6Required" => value with { Ipv6Required = true },
        "Privileged" => value with { Privileged = true },
        "RunAsRoot" => value with { RunAsRoot = true },
        "HostDbus" => value with { HostDbus = true },
        "TunDevice" => value with { TunDevice = true },
        "JoinsDeviceGroups" => value with { JoinsDeviceGroups = true },
        "CallsBackendRest" => value with { CallsBackendRest = true },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static bool Read(WorkloadPrivilegeRequirements value, string field) => field switch
    {
        "HostNetwork" => value.HostNetwork,
        "Mdns" => value.Mdns,
        "Ipv6Required" => value.Ipv6Required,
        "Privileged" => value.Privileged,
        "RunAsRoot" => value.RunAsRoot,
        "HostDbus" => value.HostDbus,
        "TunDevice" => value.TunDevice,
        "JoinsDeviceGroups" => value.JoinsDeviceGroups,
        "CallsBackendRest" => value.CallsBackendRest,
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static WorkloadPrivilegeRequirements Requirement() => new()
    {
        Kind = WorkloadKind.Service,
        Capabilities = new HashSet<string>(),
        DevicePaths = new HashSet<string>(),
        DbusPaths = new HashSet<string>(),
        HostPaths = new HashSet<string>(),
    };
}
