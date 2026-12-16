using System.Reflection;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class WorkloadPrivilegeSitesExhaustivenessTests
{
    private static readonly IReadOnlyDictionary<string, string> NotAPrivilege = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Kind"] = "the workload's shape, not something it is granted",
        ["ImageDigest"] = "identity of the image; the update diff reports a digest change on its own axis",
        ["UnsupportedPodPatchDigest"] = "carried through the dedicated unsupportedPodPatch field of the projection",
        ["Volumes"] = "itemized as volume lines, not privilege lines",
    };

    private static readonly IReadOnlyDictionary<string, string> NoOwnLine = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DbusPaths"] = "only names the socket directory inside the HostDbus line",
    };

    private static readonly IReadOnlyDictionary<string, string> NotInThePrivilegePredicate = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["HostNetwork"] = "RequiresApproval reads the network from the manifest, and the revocation split deliberately excludes it",
        ["NetworkMode"] = "RequiresApproval reads the network from the manifest, and the revocation split deliberately excludes it",
        ["Mdns"] = "informational, never an approval trigger",
        ["Ipv6Required"] = "informational, never an approval trigger",
        ["JoinsDeviceGroups"] = "only ever accompanies a bound device, which is itself privileged",
        ["CallsBackendRest"] = "a red line that has never gated approval; whether it should is a separate decision",
        ["DbusPaths"] = "only meaningful beside HostDbus, which is privileged",
    };

    private static readonly IReadOnlyDictionary<string, string?> NoParameters = new Dictionary<string, string?>();

    public static TheoryData<string> PrivilegeProperties()
    {
        var data = new TheoryData<string>();
        foreach (var property in RequirementProperties().Where(p => !NotAPrivilege.ContainsKey(p.Name)))
            data.Add(property.Name);
        return data;
    }

    public static TheoryData<string> ManifestPrivilegeProperties()
    {
        var data = new TheoryData<string>();
        foreach (var property in ManifestProperties())
            data.Add(property.Name);
        return data;
    }

    [Fact]
    public void A_workload_that_declares_nothing_has_no_privilege_line_and_is_not_privileged()
    {
        var baseline = Baseline();

        ConsentPrivilegeCatalog.Project(baseline, NoParameters).Should().BeEmpty();
        WorkloadConsentGate.IsPrivileged(baseline).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(PrivilegeProperties))]
    public void The_approval_screen_has_a_line_for_every_requirement(string propertyName)
    {
        if (NoOwnLine.ContainsKey(propertyName))
            return;

        var items = ConsentPrivilegeCatalog.Project(Raised(propertyName), NoParameters);

        items.Should().NotBeEmpty($"{propertyName} needs a line in ConsentPrivilegeCatalog.Project, or an entry in NoOwnLine");
    }

    [Theory]
    [MemberData(nameof(PrivilegeProperties))]
    public void The_privilege_predicate_counts_every_requirement_that_is_not_exempt(string propertyName)
    {
        if (NotInThePrivilegePredicate.ContainsKey(propertyName))
            return;

        WorkloadConsentGate.IsPrivileged(Raised(propertyName)).Should().BeTrue(
            $"{propertyName} must count as privileged in WorkloadConsentGate.IsPrivileged, or be listed in NotInThePrivilegePredicate");
    }

    [Theory]
    [MemberData(nameof(PrivilegeProperties))]
    public void The_type_join_keeps_every_requirement_whichever_side_holds_it(string propertyName)
    {
        var raised = Raised(propertyName);
        var property = RequirementProperties().Single(p => p.Name == propertyName);

        var onRight = TypeWorkloadRequirementsJoin.Join(Baseline(), raised);
        var onLeft = TypeWorkloadRequirementsJoin.Join(raised, Baseline());

        onRight.Should().NotBeNull();
        onLeft.Should().NotBeNull();
        property.GetValue(onRight).Should().BeEquivalentTo(property.GetValue(raised), $"{propertyName} held only on the right must survive the join");
        property.GetValue(onLeft).Should().BeEquivalentTo(property.GetValue(raised), $"{propertyName} held only on the left must survive the join");
    }

    [Fact]
    public void The_type_join_cannot_express_two_different_fs_groups_as_one()
    {
        var left = Baseline() with { FsGroup = 4242 };
        var right = Baseline() with { FsGroup = 4243 };

        TypeWorkloadRequirementsJoin.Join(left, right).Should().BeNull();
    }

    [Fact]
    public void The_type_join_cannot_express_two_different_apparmor_profiles_as_one()
    {
        var left = Baseline() with { AppArmorProfile = "profile-a" };

        TypeWorkloadRequirementsJoin.Join(left, Baseline() with { AppArmorProfile = "profile-b" }).Should().BeNull();
        TypeWorkloadRequirementsJoin.Join(left, left)!.AppArmorProfile.Should().Be("profile-a");
    }

    [Theory]
    [MemberData(nameof(PrivilegeProperties))]
    public void The_recorded_consent_reads_back_every_requirement(string propertyName)
    {
        var raised = Raised(propertyName);
        var profile = new Reeve.Domain.Workloads.ConsentedDeploymentProfile(
            new Dictionary<string, WorkloadPrivilegeRequirements> { ["w"] = raised });
        var property = RequirementProperties().Single(p => p.Name == propertyName);

        var read = ConsentColumnJson.DeserializeProfile(ConsentColumnJson.SerializeProfile(profile))!.Workloads["w"];

        property.GetValue(read).Should().BeEquivalentTo(property.GetValue(raised), $"{propertyName} must survive the stored consent column");
    }

    [Theory]
    [MemberData(nameof(ManifestPrivilegeProperties))]
    public void A_declared_privilege_needs_approval_unless_exempt(string propertyName)
    {
        if (NotInThePrivilegePredicate.ContainsKey(propertyName))
            return;

        var workload = ManifestWith(propertyName);

        WorkloadConsentGate.IsPrivileged(workload).Should().BeTrue(propertyName);
        WorkloadConsentGate.RequiresApproval(workload).Should().BeTrue(propertyName);
    }

    [Theory]
    [MemberData(nameof(ManifestPrivilegeProperties))]
    public void The_marketplace_summary_names_every_declared_privilege(string propertyName)
    {
        var summary = WorkloadDeploymentSummaryBuilder.Build(
            new DeploymentManifest { SchemaVersion = 1, Workloads = [ManifestWith(propertyName)] });

        summary!.Privileges.Should().NotBeEmpty(propertyName);
    }

    [Fact]
    public void The_exemptions_name_only_properties_that_still_exist()
    {
        var requirements = RequirementProperties().Select(p => p.Name).ToList();
        requirements.Should().Contain(NotAPrivilege.Keys);
        requirements.Should().Contain(NoOwnLine.Keys);
        requirements.Should().Contain(NotInThePrivilegePredicate.Keys);
    }

    private static WorkloadPrivilegeRequirements Baseline() => new() { Kind = WorkloadKind.SingleNode };

    private static WorkloadPrivilegeRequirements Raised(string propertyName)
    {
        var property = RequirementProperties().Single(p => p.Name == propertyName);
        var profile = Baseline();
        property.SetValue(profile, RequirementSample(property));
        return profile;
    }

    private static IEnumerable<PropertyInfo> RequirementProperties() => typeof(WorkloadPrivilegeRequirements)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.SetMethod is { IsPublic: true });

    private static IEnumerable<PropertyInfo> ManifestProperties() => typeof(WorkloadPrivileges)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.SetMethod is { IsPublic: true });

    private static object? RequirementSample(PropertyInfo property)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        if (type == typeof(NodeLocalStateRequirement))
            return new NodeLocalStateRequirement { Criticality = VolumeCriticality.Cache };
        if (type == typeof(bool))
            return true;
        if (type == typeof(int))
            return 4242;
        if (type.IsEnum)
            return Enum.GetValues(type).Cast<object>().Last();
        if (type.IsAssignableFrom(typeof(HashSet<string>)))
            return new HashSet<string>(StringComparer.Ordinal) { "sample" };
        if (type == typeof(string))
            return "sample";
        throw new InvalidOperationException(
            $"{property.Name} is a {property.PropertyType} and this guard has no sample for it; add one, or exempt it with a reason.");
    }

    private static WorkloadManifest ManifestWith(string propertyName)
    {
        var privileges = propertyName switch
        {
            nameof(WorkloadPrivileges.Privileged) => new WorkloadPrivileges { Privileged = true },
            nameof(WorkloadPrivileges.RunAsRoot) => new WorkloadPrivileges { RunAsRoot = true },
            nameof(WorkloadPrivileges.HostDbus) => new WorkloadPrivileges { HostDbus = true },
            nameof(WorkloadPrivileges.TunDevice) => new WorkloadPrivileges { TunDevice = true },
            nameof(WorkloadPrivileges.CallsBackendRest) => new WorkloadPrivileges { CallsBackendRest = true },
            nameof(WorkloadPrivileges.FsGroup) => new WorkloadPrivileges { FsGroup = 4242 },
            nameof(WorkloadPrivileges.Capabilities) => new WorkloadPrivileges { Capabilities = [WorkloadCapability.NetAdmin] },
            nameof(WorkloadPrivileges.Devices) => new WorkloadPrivileges { Devices = [new WorkloadDevice { Parameter = "serialPort" }] },
            nameof(WorkloadPrivileges.DeviceResources) => new WorkloadPrivileges
            {
                DeviceResources = [new WorkloadDeviceResource { Parameter = "gpuResource" }],
            },
            nameof(WorkloadPrivileges.HostPaths) => new WorkloadPrivileges
            {
                HostPaths = [new WorkloadHostPath { Parameter = "inspectPath", MountPath = "/host/etc" }],
            },
            nameof(WorkloadPrivileges.NodeLocalState) => new WorkloadPrivileges
            {
                NodeLocalState = new NodeLocalState { Subdir = "keys", Criticality = VolumeCriticality.Critical },
            },
            _ => throw new InvalidOperationException(
                $"{propertyName} is a declared privilege this guard has no sample for; add one, or exempt it with a reason."),
        };

        return new WorkloadManifest
        {
            Id = "w",
            DisplayName = "w",
            Image = new WorkloadImage { Ref = "registry.example.com/acme/img", Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.Service,
            Privileges = privileges,
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
        };
    }
}
