using System.Reflection;
using AwesomeAssertions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class PrivilegedWideningJudgeTests
{
    private static readonly IReadOnlyDictionary<string, string> NotAWidening = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Kind"] = "the workload's shape, not something it is granted",
        ["ImageDigest"] = "identity of the image, not a privilege",
        ["UnsupportedPodPatchDigest"] = "Docker rejects pod patches and the Kubernetes patch revalidator refuses patches beyond the declared privileges",
        ["Volumes"] = "itemized as volume lines, not privilege lines",
        ["Mdns"] = "informational, stays inside the baseline",
        ["Ipv6Required"] = "informational, stays inside the baseline",
        ["RunAsRoot"] = "root inside the container, not on the node",
        ["FsGroup"] = "a group joined for the workload's own volumes",
        ["NodeLocalState"] = "persistent state of the workload itself",
        ["CallsBackendRest"] = "a credential for the host API, not host reach",
        ["DbusPaths"] = "only names the socket directory inside the HostDbus line",
    };

    public static TheoryData<string> WideningCodes() => new()
    {
        ConsentPrivilegeCatalog.Codes.Privileged,
        ConsentPrivilegeCatalog.Codes.HostNetwork,
        ConsentPrivilegeCatalog.Codes.HostDbus,
        ConsentPrivilegeCatalog.Codes.TunDevice,
        ConsentPrivilegeCatalog.Codes.Device,
        ConsentPrivilegeCatalog.Codes.DeviceGroup,
        ConsentPrivilegeCatalog.Codes.HostPath,
        ConsentPrivilegeCatalog.Codes.NetworkModeOperatorNetwork,
        ConsentPrivilegeCatalog.Codes.NetworkUnfiltered,
    };

    public static TheoryData<string> CapabilityCodes() => new()
    {
        "capability.NET_ADMIN",
        "capability.SYS_ADMIN",
        "capability.NET_RAW",
        "capability.anything",
    };

    public static TheoryData<string> BaselineCodes() => new()
    {
        ConsentPrivilegeCatalog.Codes.RunAsRoot,
        ConsentPrivilegeCatalog.Codes.CallsBackendRest,
        ConsentPrivilegeCatalog.Codes.FsGroup,
        ConsentPrivilegeCatalog.Codes.NodeLocalState,
        ConsentPrivilegeCatalog.Codes.Mdns,
        ConsentPrivilegeCatalog.Codes.Ipv6Required,
        "capability",
        "capabilities.NET_ADMIN",
        "somethingNew",
        "",
    };

    public static TheoryData<string> WorkloadRequirementProperties()
    {
        var data = new TheoryData<string>();
        foreach (var property in RequirementProperties())
            data.Add(property.Name);
        return data;
    }

    [Theory]
    [MemberData(nameof(WideningCodes))]
    public void A_code_for_host_reach_is_a_privileged_widening(string code)
        => PrivilegedWideningJudge.IsPrivilegedWidening(code).Should().BeTrue(code);

    [Theory]
    [MemberData(nameof(CapabilityCodes))]
    public void Every_linux_capability_code_is_a_privileged_widening(string code)
        => PrivilegedWideningJudge.IsPrivilegedWidening(code).Should().BeTrue(code);

    [Theory]
    [MemberData(nameof(BaselineCodes))]
    public void A_code_that_stays_inside_the_baseline_is_not_a_privileged_widening(string code)
        => PrivilegedWideningJudge.IsPrivilegedWidening(code).Should().BeFalse(code);

    [Fact]
    public void A_code_is_matched_exactly_not_by_case()
    {
        PrivilegedWideningJudge.IsPrivilegedWidening("Privileged").Should().BeFalse();
        PrivilegedWideningJudge.IsPrivilegedWidening("CAPABILITY.NET_ADMIN").Should().BeFalse();
    }

    [Fact]
    public void A_missing_code_is_not_a_privileged_widening()
        => PrivilegedWideningJudge.IsPrivilegedWidening(null).Should().BeFalse();

    [Fact]
    public void A_workload_that_declares_nothing_does_not_widen()
        => PrivilegedWideningJudge.Widens(Baseline()).Should().BeFalse();

    [Theory]
    [MemberData(nameof(WorkloadRequirementProperties))]
    public void Every_requirement_either_widens_or_is_exempt_with_a_reason(string propertyName)
    {
        var widens = PrivilegedWideningJudge.Widens(Raised(propertyName));

        widens.Should().Be(
            !NotAWidening.ContainsKey(propertyName),
            $"{propertyName} must be judged by PrivilegedWideningJudge, or be listed in NotAWidening with a reason");
    }

    [Fact]
    public void The_exemptions_name_only_properties_that_still_exist()
        => RequirementProperties().Select(p => p.Name).Should().Contain(NotAWidening.Keys);

    [Fact]
    public void Widening_is_judged_on_the_requirements_alone()
    {
        PrivilegedWideningJudge.Widens(Baseline() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork })
            .Should().BeTrue();
        PrivilegedWideningJudge.Widens(Baseline() with { NetworkMode = WorkloadNetworkMode.Cluster })
            .Should().BeFalse();
    }

    [Fact]
    public void A_profile_widens_when_any_one_of_its_workloads_does()
    {
        var profile = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["plain"] = Baseline(),
            ["raised"] = Baseline() with { Capabilities = new HashSet<string> { "NET_ADMIN" } },
        });

        PrivilegedWideningJudge.Widens(profile).Should().BeTrue();
    }

    [Fact]
    public void A_profile_of_baseline_workloads_does_not_widen()
    {
        var profile = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["plain"] = Baseline(),
            ["root"] = Baseline() with { RunAsRoot = true, FsGroup = 1000 },
        });

        PrivilegedWideningJudge.Widens(profile).Should().BeFalse();
    }

    [Fact]
    public void An_empty_profile_does_not_widen()
        => PrivilegedWideningJudge.Widens(new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>()))
            .Should().BeFalse();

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

    private static object? RequirementSample(PropertyInfo property)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        if (type == typeof(NodeLocalStateRequirement))
            return new NodeLocalStateRequirement { Criticality = VolumeCriticality.Cache };
        if (type == typeof(IReadOnlyList<VolumeRequirement>))
            return Array.Empty<VolumeRequirement>();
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
}
