using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class DeploymentGrantPrecedenceTests
{
    private const string ModuleId = "reeve.spotify";
    private static readonly DateTimeOffset At = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);

    private static PluginGrant Grant(
        Guid repositoryId,
        string? installedVersion = null,
        string moduleId = ModuleId,
        DateTimeOffset? updatedAtUtc = null,
        bool permitsDeployment = true) =>
        new(
            repositoryId: repositoryId,
            pluginTypeId: moduleId,
            grantedCodes: permitsDeployment
                ? new[] { PluginPermissions.WorkloadsDeploy }
                : new[] { PluginPermissions.HttpOutbound },
            grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: Array.Empty<string>(),
            createdAtUtc: updatedAtUtc ?? At,
            installedVersion: installedVersion);

    [Fact]
    public void An_installed_grant_outranks_a_lower_identifier_with_nothing_installed()
    {
        var lowerWithNothingInstalled = new Guid("11111111-1111-1111-1111-111111111111");
        var higherWithAnInstall = new Guid("22222222-2222-2222-2222-222222222222");

        var ordered = DeploymentGrantPrecedence.OrderForConsent(
            [Grant(lowerWithNothingInstalled), Grant(higherWithAnInstall, installedVersion: "1.4.0")],
            ModuleId);

        ordered.Select(g => g.RepositoryId).Should().Equal(higherWithAnInstall, lowerWithNothingInstalled);
    }

    [Fact]
    public void The_copied_deploy_code_still_equals_the_one_the_platform_grants()
    {
        DeploymentGrantPrecedence.DeployCode.Should().Be(PluginPermissions.WorkloadsDeploy);
    }

    [Fact]
    public void A_real_repository_outranks_the_bundled_sentinel()
    {
        var real = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff");

        var ordered = DeploymentGrantPrecedence.Order(
            [Grant(PluginGrant.BundledRepositoryId), Grant(real)],
            ModuleId);

        ordered.Select(g => g.RepositoryId).Should().Equal(real, PluginGrant.BundledRepositoryId);
    }

    [Fact]
    public void The_more_recently_updated_of_two_equal_grants_comes_first()
    {
        var older = new Guid("11111111-1111-1111-1111-111111111111");
        var newer = new Guid("22222222-2222-2222-2222-222222222222");

        var ordered = DeploymentGrantPrecedence.Order(
            [Grant(older, updatedAtUtc: At), Grant(newer, updatedAtUtc: At.AddHours(1))],
            ModuleId);

        ordered.Select(g => g.RepositoryId).Should().Equal(newer, older);
    }

    [Fact]
    public void Module_ids_that_differ_only_by_case_are_one_module()
    {
        var repositoryId = Guid.NewGuid();

        var ordered = DeploymentGrantPrecedence.Order(
            [Grant(repositoryId, moduleId: "Reeve.Spotify")],
            ModuleId);

        ordered.Should().ContainSingle().Which.RepositoryId.Should().Be(repositoryId);
    }

    [Fact]
    public void A_revoked_grant_is_ordered_but_never_offered_for_consent()
    {
        var revoked = Guid.NewGuid();

        var all = DeploymentGrantPrecedence.Order([Grant(revoked, permitsDeployment: false)], ModuleId);
        var forConsent = DeploymentGrantPrecedence.OrderForConsent([Grant(revoked, permitsDeployment: false)], ModuleId);

        all.Should().ContainSingle();
        forConsent.Should().BeEmpty();
    }

    [Fact]
    public void Another_modules_grant_is_not_offered()
    {
        var ordered = DeploymentGrantPrecedence.Order([Grant(Guid.NewGuid(), moduleId: "reeve.hue")], ModuleId);

        ordered.Should().BeEmpty();
    }

    [Fact]
    public void A_source_keyed_lookup_also_ignores_case()
    {
        var repositoryId = Guid.NewGuid();

        var found = DeploymentGrantPrecedence.ForSource(
            [Grant(repositoryId, moduleId: "Reeve.Spotify")], repositoryId, ModuleId);

        found!.RepositoryId.Should().Be(repositoryId);
    }

    [Fact]
    public void A_source_keyed_lookup_does_not_cross_sources()
    {
        var wanted = new Guid("11111111-1111-1111-1111-111111111111");
        var other = new Guid("22222222-2222-2222-2222-222222222222");

        var found = DeploymentGrantPrecedence.ForSource([Grant(other)], wanted, ModuleId);

        found.Should().BeNull();
    }

    [Fact]
    public void A_source_keyed_lookup_still_finds_a_revoked_grant()
    {
        var repositoryId = Guid.NewGuid();

        var found = DeploymentGrantPrecedence.ForSource(
            [Grant(repositoryId, permitsDeployment: false)], repositoryId, ModuleId);

        found.Should().NotBeNull();
    }

    [Fact]
    public void The_consent_scoped_source_lookup_skips_a_revoked_grant()
    {
        var repositoryId = Guid.NewGuid();
        var grants = new[] { Grant(repositoryId, permitsDeployment: false) };

        DeploymentGrantPrecedence.ForSource(grants, repositoryId, ModuleId).Should().NotBeNull();
        DeploymentGrantPrecedence.ForSourceForConsent(grants, repositoryId, ModuleId).Should().BeNull(
            "the row is there and its profile may well be too, but it no longer permits deployment.");
    }

    [Fact]
    public void The_consent_scoped_lookup_does_not_fall_through_to_another_source()
    {
        var revokedSource = Guid.NewGuid();
        var otherSource = Guid.NewGuid();
        var grants = new[]
        {
            Grant(revokedSource, permitsDeployment: false),
            Grant(otherSource),
        };

        DeploymentGrantPrecedence.ForSourceForConsent(grants, revokedSource, ModuleId).Should().BeNull();
        DeploymentGrantPrecedence.ForSourceForConsent(grants, otherSource, ModuleId).Should().NotBeNull(
            "the other source still permits deployment, and it is a different source's answer.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("reeve.notinstalled")]
    public void A_module_id_no_grant_carries_matches_nothing(string moduleId)
    {
        DeploymentGrantPrecedence.Order([Grant(Guid.NewGuid())], moduleId).Should().BeEmpty();
    }
}
