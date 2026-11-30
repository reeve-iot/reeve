using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallGrantHostsTests
{
    private static PluginManifestPermissions Requested(string[] codes, string[] hosts) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), hosts);

    [Fact] public void NullUserHostGrant_means_grant_full_requested_hosts()
    {
        var (_, _, hosts) = PluginRepositoryService.DeriveEffectiveGrant(
            Requested(new[] { PluginPermissions.HttpOutbound }, new[] { "api.spotify.com", "*.spotify.com" }), null, null, null);
        hosts.Should().BeEquivalentTo(new[] { "api.spotify.com", "*.spotify.com" });
    }

    [Fact] public void EmptyUserHostGrant_means_deny_all()
    {
        var (_, _, hosts) = PluginRepositoryService.DeriveEffectiveGrant(
            Requested(new[] { PluginPermissions.HttpOutbound }, new[] { "api.spotify.com" }), null, null, Array.Empty<string>());
        hosts.Should().BeEmpty();
    }

    [Fact] public void Granted_host_beyond_requested_is_dropped()
    {
        var (_, _, hosts) = PluginRepositoryService.DeriveEffectiveGrant(
            Requested(new[] { PluginPermissions.HttpOutbound }, new[] { "api.spotify.com" }), null, null,
            new[] { "api.spotify.com", "evil.example.com" });
        hosts.Should().BeEquivalentTo(new[] { "api.spotify.com" });
    }

    [Fact] public void AnyHost_survives_clamp_only_when_requested()
    {
        var (_, _, hosts) = PluginRepositoryService.DeriveEffectiveGrant(
            Requested(new[] { PluginPermissions.HttpOutbound }, new[] { "*" }), null, null, new[] { "*" });
        hosts.Should().ContainSingle().Which.Should().Be("*");
    }

    [Fact]
    public void AutoUpdate_carry_forward_preserves_operator_host_de_escalation()
    {
        var repoId = Guid.NewGuid();
        var priorGrant = new PluginGrant(
            repositoryId: repoId,
            pluginTypeId: "reeve.spotify",
            grantedCodes: new[] { PluginPermissions.HttpOutbound },
            grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: new[] { "api.spotify.com" },
            createdAtUtc: DateTimeOffset.UtcNow);

        var newManifestPermissions = Requested(
            codes: new[] { PluginPermissions.HttpOutbound },
            hosts: new[] { "api.spotify.com", "accounts.spotify.com" });

        var carryForwardHosts = priorGrant.GrantedHosts().ToList();

        var (_, _, effectiveHosts) = PluginRepositoryService.DeriveEffectiveGrant(
            newManifestPermissions,
            userGrantedCodes: priorGrant.GrantedCodes().ToList(),
            userGrantedDeviceTypes: priorGrant.GrantedDeviceTypes().ToList(),
            userGrantedHosts: carryForwardHosts);

        effectiveHosts.Should().BeEquivalentTo(new[] { "api.spotify.com" },
            "auto-update must not silently re-grant hosts the operator previously withheld");
        effectiveHosts.Should().NotContain("accounts.spotify.com",
            "the operator's decision to withhold accounts.spotify.com must survive the update");
    }

    [Fact]
    public void AutoUpdate_missing_prior_grant_falls_back_to_deny_all_not_grant_all()
    {
        var carryForwardHosts = new List<string>();

        var newManifestPermissions = Requested(
            codes: new[] { PluginPermissions.HttpOutbound },
            hosts: new[] { "api.spotify.com", "accounts.spotify.com" });

        var (_, _, effectiveHosts) = PluginRepositoryService.DeriveEffectiveGrant(
            newManifestPermissions,
            userGrantedCodes: new List<string>(),
            userGrantedDeviceTypes: new List<string>(),
            userGrantedHosts: carryForwardHosts);

        effectiveHosts.Should().BeEmpty(
            "an empty carry-forward must mean deny-all egress, not grant-all — null would grant-all");
    }
}
