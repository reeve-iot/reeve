using AwesomeAssertions;
using Reeve.Domain.Permissions;

namespace Reeve.Domain.Tests;

public sealed class PermissionCodesTests
{
    [Fact]
    public void Egress_codes_are_grantable_rbac_codes()
    {
        PermissionCodes.All.Should().Contain(PermissionCodes.EgressView);
        PermissionCodes.All.Should().Contain(PermissionCodes.EgressManage);
    }

    [Fact]
    public void All_contains_ScenesManage()
    {
        PermissionCodes.All.Should().Contain(PermissionCodes.ScenesManage);
    }

    [Fact]
    public void All_contains_no_plugin_specific_codes()
    {
        string[] pluginPrefixes = ["bluetooth.", "zwave.", "z-wave.", "matter.", "zigbee.", "esphome.", "tuya."];

        var offenders = PermissionCodes.All
            .Where(code => pluginPrefixes.Any(prefix => code.StartsWith(prefix, StringComparison.Ordinal)))
            .ToArray();

        offenders.Should().BeEmpty(
            because: "a core RBAC code must not be named after a specific plugin or protocol");
    }

    [Fact]
    public void All_codes_match_lowercase_dot_separated_pattern()
    {
        foreach (var code in PermissionCodes.All)
        {
            code.Should().MatchRegex(@"^[a-z]+(?:-[a-z]+)*(\.[a-z]+(?:-[a-z]+)*)+$", because: $"permission code '{code}' should be lowercase, dot-separated, with optional inner hyphens per segment");
        }
    }

    [Fact]
    public void All_has_no_duplicate_codes()
    {
        PermissionCodes.All.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void WorkloadsApprove_is_a_grantable_rbac_code()
    {
        PermissionCodes.All.Should().Contain(PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public void WorkloadsApprove_is_the_human_code_not_the_plugin_deploy_code()
    {
        PermissionCodes.All.Should().NotContain("workloads.deploy");
    }
}
