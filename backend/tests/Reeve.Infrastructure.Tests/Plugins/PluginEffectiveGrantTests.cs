using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEffectiveGrantTests
{
    private static PluginManifestPermissions Requested(
        string[] codes, string[]? deviceTypes = null, string[]? hosts = null)
        => new(codes, Array.Empty<string>(), deviceTypes ?? Array.Empty<string>(), hosts ?? Array.Empty<string>());

    private static (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
        IReadOnlyCollection<string> Hosts) Stored(
        string[] codes, string[]? deviceTypes = null, string[]? hosts = null)
        => (codes, deviceTypes ?? Array.Empty<string>(), hosts ?? Array.Empty<string>());

    [Fact]
    public void The_same_sets_in_a_different_order_still_match()
    {
        var repositoryId = Guid.NewGuid();
        var requested = Requested(
            [PluginPermissions.DevicesRead, PluginPermissions.Cache],
            hosts: ["api.example", "cdn.example"]);

        var first = PluginEffectiveGrant.Resolve(repositoryId, requested,
            Stored([PluginPermissions.DevicesRead, PluginPermissions.Cache], hosts: ["api.example", "cdn.example"]));
        var second = PluginEffectiveGrant.Resolve(repositoryId, requested,
            Stored([PluginPermissions.Cache, PluginPermissions.DevicesRead], hosts: ["cdn.example", "api.example"]));

        first.Matches(second).Should().BeTrue("the clamp produces sets, not sequences");
    }

    [Fact]
    public void A_dropped_code_is_a_mismatch()
    {
        var requested = Requested([PluginPermissions.DevicesRead, PluginPermissions.Cache]);
        var held = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested,
            Stored([PluginPermissions.DevicesRead, PluginPermissions.Cache]));
        var now = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested, Stored([PluginPermissions.DevicesRead]));

        held.Matches(now).Should().BeFalse();
    }

    [Fact]
    public void A_dropped_host_token_is_a_mismatch()
    {
        var requested = Requested([PluginPermissions.HttpOutbound], hosts: ["api.example", "cdn.example"]);
        var held = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested,
            Stored([PluginPermissions.HttpOutbound], hosts: ["api.example", "cdn.example"]));
        var now = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested,
            Stored([PluginPermissions.HttpOutbound], hosts: ["api.example"]));

        held.Matches(now).Should().BeFalse("egress narrowed to fewer hosts is a revoked capability");
    }

    [Fact]
    public void A_narrowed_device_type_is_a_mismatch()
    {
        var requested = Requested([PluginPermissions.DevicesRead], deviceTypes: ["Climate", "Lock"]);
        var held = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested,
            Stored([PluginPermissions.DevicesRead], deviceTypes: ["Climate", "Lock"]));
        var now = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested,
            Stored([PluginPermissions.DevicesRead], deviceTypes: ["Climate"]));

        held.Matches(now).Should().BeFalse();
    }

    [Fact]
    public void A_bundled_type_with_no_row_runs_at_what_it_requested()
    {
        var requested = Requested([PluginPermissions.DevicesRead], hosts: ["api.example"]);

        var grant = PluginEffectiveGrant.Resolve(PluginGrant.BundledRepositoryId, requested, stored: null);

        grant.Codes.Should().BeEquivalentTo([PluginPermissions.DevicesRead]);
        grant.Hosts.Tokens.Should().BeEquivalentTo(["api.example"]);
    }

    [Fact]
    public void A_non_bundled_type_with_no_row_resolves_to_nothing()
    {
        var requested = Requested([PluginPermissions.DevicesRead], hosts: ["api.example"]);

        var grant = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested, stored: null);

        grant.Codes.Should().BeEmpty();
        grant.Hosts.Should().BeSameAs(PluginHostScope.DenyAll);
    }

    [Fact]
    public void Codes_outside_the_requested_set_are_dropped()
    {
        var requested = Requested([PluginPermissions.DevicesRead]);

        var grant = PluginEffectiveGrant.Resolve(Guid.NewGuid(), requested,
            Stored([PluginPermissions.DevicesRead, PluginPermissions.Cache]));

        grant.Codes.Should().BeEquivalentTo([PluginPermissions.DevicesRead]);
    }
}
