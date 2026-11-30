using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallGrantPersistenceTests
{
    private static PluginManifestPermissions Requested(
        string[]? codes = null, string[]? required = null, string[]? deviceTypes = null) =>
        new(codes ?? Array.Empty<string>(), required ?? Array.Empty<string>(), deviceTypes ?? Array.Empty<string>(), Array.Empty<string>());

    [Fact]
    public void NullUserGrant_means_grant_full_requested_set()
    {
        var requested = Requested(codes: new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound });

        var (codes, _, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requestedCodesAndTypes: requested,
            userGrantedCodes: null,
            userGrantedDeviceTypes: null);

        codes.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound });
    }

    [Fact]
    public void EmptyUserGrant_means_grant_nothing()
    {
        var requested = Requested(codes: new[] { PluginPermissions.DevicesRead });

        var (codes, _, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested, userGrantedCodes: Array.Empty<string>(), userGrantedDeviceTypes: null);

        codes.Should().BeEmpty();
    }

    [Fact]
    public void Clamps_user_grant_to_requested_set_drops_codes_beyond_requested()
    {
        var requested = Requested(codes: new[] { PluginPermissions.DevicesRead });

        var (codes, _, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested,
            userGrantedCodes: new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl },
            userGrantedDeviceTypes: null);

        codes.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
    }

    [Fact]
    public void Unchecking_a_required_code_still_excludes_it_from_grant()
    {
        var requested = Requested(
            codes: new[] { PluginPermissions.DevicesRead, PluginPermissions.DevicesControl },
            required: new[] { PluginPermissions.DevicesControl });

        var (codes, _, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested,
            userGrantedCodes: new[] { PluginPermissions.DevicesRead },
            userGrantedDeviceTypes: null);

        codes.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
        codes.Should().NotContain(PluginPermissions.DevicesControl);
    }

    [Fact]
    public void Clamps_device_types_to_requested_and_canonicalises()
    {
        var requested = Requested(
            codes: new[] { PluginPermissions.DevicesRead },
            deviceTypes: new[] { "Climate", "Lock" });

        var (_, types, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested,
            userGrantedCodes: new[] { PluginPermissions.DevicesRead },
            userGrantedDeviceTypes: new[] { "climate", "MediaPlayer" });

        types.Should().BeEquivalentTo(new[] { "Climate" });
    }

    [Fact]
    public void Null_device_types_with_all_requested_means_all_persisted_as_empty()
    {
        var requested = Requested(codes: new[] { PluginPermissions.DevicesRead }, deviceTypes: Array.Empty<string>());

        var (_, types, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested, userGrantedCodes: null, userGrantedDeviceTypes: null);

        types.Should().BeEmpty();
    }

    [Fact]
    public void WorkloadsDeploy_survives_the_clamp_when_requested_and_granted()
    {
        var requested = Requested(codes: new[] { PluginPermissions.WorkloadsDeploy, PluginPermissions.HttpOutbound });

        var (codes, _, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested,
            userGrantedCodes: new[] { PluginPermissions.WorkloadsDeploy },
            userGrantedDeviceTypes: null);

        codes.Should().BeEquivalentTo(new[] { PluginPermissions.WorkloadsDeploy });
    }

    [Fact]
    public void WorkloadsDeploy_is_dropped_when_granted_but_never_requested()
    {
        var requested = Requested(codes: new[] { PluginPermissions.HttpOutbound });

        var (codes, _, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested,
            userGrantedCodes: new[] { PluginPermissions.HttpOutbound, PluginPermissions.WorkloadsDeploy },
            userGrantedDeviceTypes: null);

        codes.Should().BeEquivalentTo(new[] { PluginPermissions.HttpOutbound });
        codes.Should().NotContain(PluginPermissions.WorkloadsDeploy);
    }

    [Fact]
    public void FirstParty_NullUserGrant_PersistsRequestedAsGranted()
    {
        var requested = Requested(
            codes: new[] { PluginPermissions.DevicesRead, PluginPermissions.UsersPush },
            deviceTypes: new[] { "Light" });

        var (codes, types, _) = PluginRepositoryService.DeriveEffectiveGrant(
            requested, userGrantedCodes: null, userGrantedDeviceTypes: null);

        codes.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead, PluginPermissions.UsersPush });
        types.Should().BeEquivalentTo(new[] { "Light" });
    }
}
