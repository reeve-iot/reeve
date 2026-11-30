using AwesomeAssertions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;
using Reeve.Infrastructure.Workloads.Update;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class DeploymentPermitEvaluatorTests
{
    private static WorkloadManifest Workload(
        string id = "w",
        string? digest = null,
        WorkloadKind kind = WorkloadKind.SingleNode,
        WorkloadNetwork? network = null,
        WorkloadPrivileges? privileges = null,
        IReadOnlyList<WorkloadVolume>? volumes = null,
        string protocolVersion = "1",
        string protocolMinSupported = "1",
        IReadOnlyList<WorkloadParameter>? parameters = null,
        UnsupportedPodPatch? patch = null)
        => new()
        {
            Id = id,
            DisplayName = id.ToUpperInvariant(),
            Image = new WorkloadImage { Ref = "reg/img", Digest = digest ?? "sha256:" + new string('a', 64) },
            Kind = kind,
            Network = network,
            Privileges = privileges,
            Volumes = volumes ?? Array.Empty<WorkloadVolume>(),
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            Parameters = parameters ?? Array.Empty<WorkloadParameter>(),
            UnsupportedPodPatch = patch,
        };

    private static WorkloadVolume Volume() => new() { Id = "data", MountPath = "/data", Size = "1Gi", Criticality = VolumeCriticality.Cache };

    private static UnsupportedPodPatch PodPatch(string rawJson)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(rawJson);
        return new UnsupportedPodPatch { RawJson = rawJson, Body = doc.RootElement.Clone() };
    }

    private static DeploymentManifest Manifest(params WorkloadManifest[] workloads)
        => new() { SchemaVersion = 1, Workloads = workloads };

    private static string Digest(char c) => "sha256:" + new string(c, 64);

    private static WorkloadParameter Param(string name, bool required, string? @default = null)
        => new() { Name = name, Type = WorkloadParameterType.Text, Required = required, Default = @default };

    private static WorkloadPrivilegeRequirements ProfileOf(WorkloadManifest w)
        => WorkloadPrivilegeRequirements.FromWorkload(w, new Dictionary<string, string>());

    private static IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> ProfilesOf(DeploymentManifest m)
        => m.Workloads.ToDictionary(w => w.Id, ProfileOf, StringComparer.Ordinal);

    private static WorkloadDeploymentDiff DiffOf(DeploymentManifest prev, DeploymentManifest cand)
        => WorkloadDeploymentDiff.Compute(
            prev,
            ProfilesOf(prev),
            new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal),
            cand,
            ProfilesOf(cand));

    private static DeploymentPermitDecision Evaluate(DeploymentManifest prev, DeploymentManifest cand)
        => Grade(DiffOf(prev, cand), cand, DeploymentPermitContribution.None);

    private static DeploymentPermitDecision Grade(
        WorkloadDeploymentDiff diff, DeploymentManifest candidate, DeploymentPermitContribution contribution)
        => DeploymentPermitEvaluator.Evaluate(DeploymentPermitFacts.FromDiff(diff), candidate, contribution);

    [Fact]
    public void Unchanged_deployment_auto_approves_with_no_reasons_or_notes()
    {
        var m = Manifest(Workload(digest: Digest('a')));

        var decision = Grade(DiffOf(m, m), m, DeploymentPermitContribution.None);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty();
        decision.InformationalNotes.Should().BeEmpty();
    }

    [Fact]
    public void Digest_only_change_auto_approves()
    {
        var prev = Manifest(Workload(digest: Digest('a')));
        var cand = Manifest(Workload(digest: Digest('b')));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty();
    }

    [Fact]
    public void Security_narrowing_auto_approves_and_narrowed_fields_are_info_not_park()
    {
        var prev = Manifest(Workload(privileges: new WorkloadPrivileges
        {
            Capabilities = new[] { WorkloadCapability.SysAdmin },
        }));
        var cand = Manifest(Workload());

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty();
        decision.InformationalNotes.Should().Contain(n => n.Contains("SYS_ADMIN"));
    }

    [Theory]
    [InlineData("privileged")]
    [InlineData("sysadmin")]
    [InlineData("hostDbus")]
    public void Security_escalation_parks_naming_the_field(string kind)
    {
        var privileges = kind switch
        {
            "privileged" => new WorkloadPrivileges { Privileged = true },
            "sysadmin" => new WorkloadPrivileges { Capabilities = new[] { WorkloadCapability.SysAdmin } },
            "hostDbus" => new WorkloadPrivileges { HostDbus = true },
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(privileges: privileges));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.ParkReasons.Should().Contain(r => r.Kind == DeploymentParkReasonKind.SecurityEscalation);
        var reason = decision.ParkReasons.Single(r => r.Kind == DeploymentParkReasonKind.SecurityEscalation);
        reason.Fields.Should().NotBeEmpty();
        reason.Detail.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Widening_a_device_path_parks_as_escalation()
    {
        var wPrev = Workload(privileges: new WorkloadPrivileges
        {
            Devices = new[] { new WorkloadDevice { Parameter = "serial" } },
        });
        var wCand = Workload(privileges: new WorkloadPrivileges
        {
            Devices = new[] { new WorkloadDevice { Parameter = "serial" } },
        });
        var prev = Manifest(wPrev);
        var cand = Manifest(wCand);

        var prevProfiles = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["w"] = WorkloadPrivilegeRequirements.FromWorkload(wPrev, new Dictionary<string, string> { ["serial"] = "/dev/ttyUSB0" }),
        };
        var candProfiles = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["w"] = WorkloadPrivilegeRequirements.FromWorkload(wCand, new Dictionary<string, string> { ["serial"] = "/dev/ttyUSB1" }),
        };

        var diff = WorkloadDeploymentDiff.Compute(
            prev, prevProfiles,
            new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal),
            cand, candProfiles);
        var decision = Grade(diff, cand, DeploymentPermitContribution.None);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.ParkReasons.Should().Contain(r =>
            r.Kind == DeploymentParkReasonKind.SecurityEscalation &&
            r.Fields.Any(f => f.Contains("/dev/ttyUSB1")));
    }

    [Fact]
    public void Volume_growth_only_auto_approves_with_a_note_and_never_parks()
    {
        var prev = Manifest(Workload(volumes: new[]
        {
            new WorkloadVolume { Id = "cache", MountPath = "/cache", Size = "64Mi", Criticality = VolumeCriticality.Cache },
        }));
        var cand = Manifest(Workload(volumes: new[]
        {
            new WorkloadVolume { Id = "cache", MountPath = "/cache", Size = "1Gi", Criticality = VolumeCriticality.Cache },
        }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty("a volume size bump is informational, never a park reason");
        decision.InformationalNotes.Should().Contain(n => n.Contains("64Mi → 1Gi"));
    }

    [Fact]
    public void Added_volume_only_auto_approves_with_a_note_and_never_parks()
    {
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(volumes: new[]
        {
            new WorkloadVolume { Id = "newcache", MountPath = "/nc", Size = "128Mi", Criticality = VolumeCriticality.Cache },
        }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty();
        decision.InformationalNotes.Should().Contain(n => n.Contains("newcache"));
    }




    [Fact]
    public void New_required_parameter_parks_naming_it()
    {
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(parameters: new[] { Param("apiToken", required: true) }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        var reason = decision.ParkReasons.Single(r => r.Kind == DeploymentParkReasonKind.NewRequiredParameters);
        reason.Fields.Should().Contain("apiToken");
        reason.Detail.Should().Contain("apiToken");
    }

    [Fact]
    public void New_optional_parameter_does_not_park()
    {
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(parameters: new[] { Param("nickname", required: false) }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
    }

    [Fact]
    public void New_defaulted_required_parameter_does_not_park()
    {
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(parameters: new[] { Param("region", required: true, @default: "eu") }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
    }

    [Fact]
    public void Added_workload_with_privileged_profile_parks()
    {
        var prev = Manifest(Workload(id: "a"));
        var cand = Manifest(
            Workload(id: "a"),
            Workload(id: "b", privileges: new WorkloadPrivileges { Privileged = true }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.ParkReasons.Should().Contain(r =>
            r.Kind == DeploymentParkReasonKind.WorkloadAdded && r.Fields.Contains("b"));
    }

    [Fact]
    public void Added_non_privileged_workload_does_not_park()
    {
        var prev = Manifest(Workload(id: "a"));
        var cand = Manifest(Workload(id: "a"), Workload(id: "b"));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.InformationalNotes.Should().Contain(n => n.Contains("b"));
    }

    private static IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> ProfilesOfWith(
        DeploymentManifest m, IReadOnlyDictionary<string, string> resolved)
        => m.Workloads.ToDictionary(w => w.Id, w => WorkloadPrivilegeRequirements.FromWorkload(w, resolved), StringComparer.Ordinal);

    private static DeploymentPermitDecision EvaluateNoHost(WorkloadDeploymentDiff diff, DeploymentManifest candidate)
        => Grade(diff, candidate, DeploymentPermitContribution.None);

    private static DeploymentPermitDecision EvaluateWithProfiles(
        DeploymentManifest prev, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> prevProfiles,
        DeploymentManifest cand, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> candProfiles)
        => EvaluateNoHost(WorkloadDeploymentDiff.Compute(
            prev,
            prevProfiles,
            new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal),
            cand,
            candProfiles), cand);

    private static readonly Dictionary<string, string> OnOperatorNetwork = new(StringComparer.Ordinal)
    {
        ["network.mode"] = "operatorNetwork",
        ["network.attachments"] = "macvlan-lan",
    };

    [Fact]
    public void A_NetworkMode_escalation_parks_as_SecurityEscalation()
    {
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(network: new WorkloadNetwork { HostNetwork = true }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.ParkReasons.Should().Contain(r =>
            r.Kind == DeploymentParkReasonKind.SecurityEscalation
            && r.Fields.Any(f => f.Contains("NetworkMode") && f.Contains("cluster") && f.Contains("hostNetwork")));
    }

    [Fact]
    public void The_lateral_hostNetwork_to_operatorNetwork_parks_as_SecurityEscalation_with_no_narrowed_HostNetwork_line()
    {
        var m = Manifest(Workload(network: new WorkloadNetwork { HostNetwork = true }));

        var decision = EvaluateWithProfiles(m, ProfilesOf(m), m, ProfilesOfWith(m, OnOperatorNetwork));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.ParkReasons.Should().Contain(r =>
            r.Kind == DeploymentParkReasonKind.SecurityEscalation
            && r.Fields.Any(f => f.Contains("NetworkMode") && f.Contains("operatorNetwork")));
        decision.ParkReasons.Should().NotContain(r => r.Fields.Any(f => f.Contains("HostNetwork")));
        decision.InformationalNotes.Should().NotContain(n => n.Contains("HostNetwork"));
    }

    [Fact]
    public void A_move_to_cluster_is_a_narrowing_that_auto_approves_and_never_parks()
    {
        var m = Manifest(Workload(network: new WorkloadNetwork { HostNetwork = true }));

        var decision = EvaluateWithProfiles(m, ProfilesOfWith(m, OnOperatorNetwork), m, ProfilesOfWith(
            m, new Dictionary<string, string>(StringComparer.Ordinal) { ["network.mode"] = "cluster" }));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty();
    }

    [Fact]
    public void An_attachment_NAME_change_with_an_unchanged_mode_does_not_park()
    {
        var m = Manifest(Workload(network: new WorkloadNetwork { HostNetwork = true }));

        var decision = EvaluateWithProfiles(
            m,
            ProfilesOfWith(m, OnOperatorNetwork),
            m,
            ProfilesOfWith(m, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["network.mode"] = "operatorNetwork",
                ["network.attachments"] = "iot-macvlan-lab,cams",
            }));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty();
        decision.InformationalNotes.Should().BeEmpty("a name change is not even an informational consent note");
    }

    [Fact]
    public void Added_hostNetwork_only_workload_parks()
    {
        var prev = Manifest(Workload(id: "a"));
        var cand = Manifest(
            Workload(id: "a"),
            Workload(id: "b", network: new WorkloadNetwork { HostNetwork = true }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park,
            "an added workload whose only red-list privilege is hostNetwork requires workloads.approve — it must not auto-apply");
        decision.ParkReasons.Should().Contain(r =>
            r.Kind == DeploymentParkReasonKind.WorkloadAdded && r.Fields.Contains("b"));
    }

    [Fact]
    public void Added_unsupportedPodPatch_only_workload_parks()
    {
        var prev = Manifest(Workload(id: "a"));
        var cand = Manifest(
            Workload(id: "a"),
            Workload(id: "b", patch: PodPatch("""[ { "op": "add", "path": "/spec/template/spec/hostPID", "value": true } ]""")));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park,
            "an added workload carrying a raw unsupportedPodPatch escape hatch requires workloads.approve — it must not auto-apply");
        decision.ParkReasons.Should().Contain(r =>
            r.Kind == DeploymentParkReasonKind.WorkloadAdded && r.Fields.Contains("b"));
    }

    [Fact]
    public void Added_fsGroup_only_workload_parks()
    {
        var prev = Manifest(Workload(id: "a"));
        var cand = Manifest(
            Workload(id: "a"),
            Workload(id: "b", privileges: new WorkloadPrivileges { FsGroup = 4242 }, volumes: [Volume()]));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park,
            "an added workload that joins a group to own its volumes must not auto-apply");
        decision.ParkReasons.Should().Contain(r =>
            r.Kind == DeploymentParkReasonKind.WorkloadAdded && r.Fields.Contains("b"));
    }

    [Fact]
    public void An_update_that_adds_an_fsGroup_to_an_existing_workload_parks()
    {
        var prev = Manifest(Workload(id: "a", volumes: [Volume()]));
        var cand = Manifest(Workload(id: "a", privileges: new WorkloadPrivileges { FsGroup = 4242 }, volumes: [Volume()]));

        Evaluate(prev, cand).Outcome.Should().Be(DeploymentPermitOutcome.Park);
    }

    [Fact]
    public void Added_informational_only_network_workload_does_not_park()
    {
        var prev = Manifest(Workload(id: "a"));
        var cand = Manifest(
            Workload(id: "a"),
            Workload(id: "b", network: new WorkloadNetwork { Mdns = true, Ipv6Required = true }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove,
            "mdns/ipv6 are informational, never a red-list approval trigger — no over-refusal");
        decision.ParkReasons.Should().NotContain(r => r.Kind == DeploymentParkReasonKind.WorkloadAdded);
        decision.InformationalNotes.Should().Contain(n => n.Contains("b"));
    }

    [Fact]
    public void Escalation_plus_new_param_plus_volume_growth_parks_with_both_reasons_and_volume_note()
    {
        var prev = Manifest(Workload(volumes: new[]
        {
            new WorkloadVolume { Id = "cache", MountPath = "/cache", Size = "64Mi", Criticality = VolumeCriticality.Cache },
        }));
        var cand = Manifest(Workload(
            privileges: new WorkloadPrivileges { Privileged = true },
            volumes: new[]
            {
                new WorkloadVolume { Id = "cache", MountPath = "/cache", Size = "256Mi", Criticality = VolumeCriticality.Cache },
            },
            parameters: new[] { Param("apiToken", required: true) }));

        var decision = Evaluate(prev, cand);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.ParkReasons.Should().Contain(r => r.Kind == DeploymentParkReasonKind.SecurityEscalation);
        decision.ParkReasons.Should().Contain(r => r.Kind == DeploymentParkReasonKind.NewRequiredParameters);
        decision.InformationalNotes.Should().Contain(n => n.Contains("64Mi → 256Mi"));
    }

    private static readonly DeploymentParkReason HostFloorRaise = new()
    {
        Kind = DeploymentParkReasonKind.ProtocolFloorRaise,
        Detail = "contributed by the host",
        Fields = ["[w]"],
    };

    [Fact]
    public void Park_reasons_are_sorted_deterministically_by_kind()
    {
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(
            privileges: new WorkloadPrivileges { Privileged = true },
            parameters: new[] { Param("token", required: true) }));

        var decision = Grade(DiffOf(prev, cand), cand,
            new DeploymentPermitContribution { ParkReasons = [HostFloorRaise] });

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        var kinds = decision.ParkReasons.Select(r => r.Kind).ToList();
        kinds.Should().BeInAscendingOrder("park reasons must be deterministically ordered");
        kinds.Should().Contain(new[]
        {
            DeploymentParkReasonKind.SecurityEscalation,
            DeploymentParkReasonKind.ProtocolFloorRaise,
            DeploymentParkReasonKind.NewRequiredParameters,
        });
    }

    [Fact]
    public void Evaluate_is_pure_same_diff_same_decision()
    {
        var prev = Manifest(Workload());
        var cand = Manifest(Workload(privileges: new WorkloadPrivileges { Privileged = true }));
        var diff = DiffOf(prev, cand);

        var a = Grade(diff, cand, DeploymentPermitContribution.None);
        var b = Grade(diff, cand, DeploymentPermitContribution.None);

        a.Should().BeEquivalentTo(b);
    }
}
