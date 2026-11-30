using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginGrantValidationTests
{
    private static PluginManifestPermissions Requested(
        string[]? codes = null, string[]? required = null, string[]? types = null, string[]? hosts = null) =>
        new(codes ?? [], required ?? [], types ?? [], hosts ?? []);

    [Fact]
    public void Validate_passes_through_a_subset_grant()
    {
        var v = PluginGrantValidation.Validate(
            Requested(codes: ["http.outbound", "devices.read"], hosts: ["*"]),
            desiredCodes: ["http.outbound"], desiredDeviceTypes: [], desiredHosts: ["*"]);
        v.Codes.Should().Equal("http.outbound");
        v.Hosts.Should().Equal(PluginHostScope.AnyHostToken);
    }

    [Fact]
    public void Validate_rejects_a_code_beyond_the_requested_set()
    {
        var act = () => PluginGrantValidation.Validate(
            Requested(codes: ["devices.read"]),
            desiredCodes: ["http.outbound"], desiredDeviceTypes: [], desiredHosts: []);
        act.Should().Throw<ArgumentException>().WithMessage("*http.outbound*not requested*");
    }

    [Fact]
    public void Validate_allows_narrowing_an_all_types_plugin_to_a_subset()
    {
        var v = PluginGrantValidation.Validate(
            Requested(codes: ["devices.read"], types: []),
            desiredCodes: ["devices.read"], desiredDeviceTypes: ["Light"], desiredHosts: []);
        v.DeviceTypes.Should().Equal("Light");
    }

    [Fact]
    public void Creating_a_grant_that_omits_a_required_code_is_refused()
    {
        var act = () => PluginGrantValidation.Validate(
            Requested(codes: ["devices.read", "devices.control"], required: ["devices.control"]),
            desiredCodes: ["devices.read"], desiredDeviceTypes: [], desiredHosts: []);

        act.Should().Throw<PluginRequiredPermissionsWithheldException>()
            .Which.MissingCodes.Should().Equal("devices.control");
    }

    [Fact]
    public void Creating_a_grant_that_includes_the_required_code_passes()
    {
        var v = PluginGrantValidation.Validate(
            Requested(codes: ["devices.read", "devices.control"], required: ["devices.control"]),
            desiredCodes: ["devices.read", "devices.control"], desiredDeviceTypes: [], desiredHosts: []);

        v.Codes.Should().BeEquivalentTo("devices.read", "devices.control");
    }

    [Fact]
    public void Revoking_a_currently_granted_required_code_is_refused()
    {
        var act = () => PluginGrantValidation.Validate(
            Requested(codes: ["devices.read", "devices.control"], required: ["devices.control"]),
            desiredCodes: ["devices.read"], desiredDeviceTypes: [], desiredHosts: [],
            currentlyGrantedCodes: ["devices.read", "devices.control"]);

        act.Should().Throw<PluginRequiredPermissionsWithheldException>()
            .Which.MissingCodes.Should().Equal("devices.control");
    }

    [Fact]
    public void A_grant_already_missing_a_required_code_can_still_be_saved_unchanged()
    {
        var v = PluginGrantValidation.Validate(
            Requested(codes: ["devices.read", "devices.control"], required: ["devices.control"], types: ["Light", "Climate"]),
            desiredCodes: ["devices.read"], desiredDeviceTypes: ["Light"], desiredHosts: [],
            currentlyGrantedCodes: ["devices.read"]);

        v.Codes.Should().Equal("devices.read");
        v.DeviceTypes.Should().Equal("Light");
    }

    [Fact]
    public void Revoking_an_optional_code_is_still_allowed()
    {
        var v = PluginGrantValidation.Validate(
            Requested(codes: ["devices.read", "devices.control"], required: ["devices.control"]),
            desiredCodes: ["devices.control"], desiredDeviceTypes: [], desiredHosts: [],
            currentlyGrantedCodes: ["devices.read", "devices.control"]);

        v.Codes.Should().Equal("devices.control");
    }

    [Fact]
    public void An_over_grant_is_still_a_400_even_when_a_required_code_is_also_withheld()
    {
        var act = () => PluginGrantValidation.Validate(
            Requested(codes: ["devices.read", "devices.control"], required: ["devices.control"]),
            desiredCodes: ["notifications.send"], desiredDeviceTypes: [], desiredHosts: []);

        act.Should().Throw<ArgumentException>().WithMessage("*notifications.send*not requested*");
    }
}
