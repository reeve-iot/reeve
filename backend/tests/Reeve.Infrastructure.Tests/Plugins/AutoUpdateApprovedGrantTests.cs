using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class AutoUpdateApprovedGrantTests
{
    private static PluginManifestPermissions Request(string codes = "", string required = "", string types = "") =>
        new(Split(codes), Split(required), Split(types), []);

    private static PluginManifestPermissions? Typed(string? types) => types is null ? null : Request("devices.read", types: types);

    private static string[] Split(string csv) => csv.Split(',', StringSplitOptions.RemoveEmptyEntries);

    [Theory]
    [InlineData("devices.read", "devices.read,devices.control", "devices.read,devices.control,scenes.control", "", "devices.read,scenes.control")]
    [InlineData("devices.read", "devices.read,devices.control", "devices.read,devices.control", "devices.control", "devices.read,devices.control")]
    [InlineData("devices.read,cache", "devices.read,cache", "devices.read", "", "devices.read,cache")]
    [InlineData("", "devices.read,cache", "devices.read,cache,storage", "", "storage")]
    public void Codes_carry_the_grant_and_add_only_what_the_candidate_newly_requests_or_requires(
        string granted, string installed, string candidate, string candidateRequired, string expected)
    {
        AutoUpdateApprovedGrant.Codes(Split(granted), Request(installed), Request(candidate, candidateRequired))
            .Should().BeEquivalentTo(Split(expected));
    }

    [Fact]
    public void Without_an_installed_manifest_only_the_required_codes_are_added_to_the_grant()
    {
        AutoUpdateApprovedGrant.Codes(["devices.read"], null, Request("devices.read,devices.control,scenes.control", "scenes.control"))
            .Should().BeEquivalentTo(["devices.read", "scenes.control"]);
    }

    [Theory]
    [InlineData("devices.read", "devices.read", "")]
    [InlineData("", "devices.read", "devices.read")]
    [InlineData("", "devices.read,cache", "cache,devices.read")]
    public void A_required_code_missing_from_the_grant_is_forced_only_when_the_park_listed_it(
        string granted, string required, string parkedMissing)
    {
        var act = () => AutoUpdateApprovedGrant.EnsureParkListedForcedCodes(
            Split(granted), Request("devices.read,cache", required), Split(parkedMissing));

        act.Should().NotThrow();
    }

    [Fact]
    public void A_required_code_withdrawn_after_the_park_refuses_the_approval()
    {
        var act = () => AutoUpdateApprovedGrant.EnsureParkListedForcedCodes(
            [], Request("devices.read,cache", "devices.read,cache"), ["cache"]);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be(AutoUpdateApprovedGrant.ApprovalOutdatedReason);
    }

    [Theory]
    [InlineData("Light", "Light,Switch", "Light,Switch,Climate", "Light,Climate")]
    [InlineData("", "", "Light,Switch", "Light,Switch")]
    [InlineData("Light", "", "Light,Switch", "Light")]
    [InlineData("Light", "Light,Switch", "", "Light")]
    [InlineData("Light,Switch", "Light,Switch", "", "")]
    [InlineData("", "", "", "")]
    [InlineData("", "Light", "Light,Switch", "Switch")]
    [InlineData("", "Light", "Light", "")]
    [InlineData("Light", "", "", "Light")]
    [InlineData("Light,Climate", "Light,Switch", "", "Light")]
    public void Device_types_carry_the_grant_and_add_only_what_the_candidate_newly_requests(
        string granted, string installed, string candidate, string expected)
    {
        AutoUpdateApprovedGrant.DeviceTypes(Split(granted), Typed(installed), Typed(candidate)!)
            .Should().BeEquivalentTo(Split(expected));
    }

    [Theory]
    [InlineData("", "Light,Switch", "")]
    [InlineData("", null, "")]
    [InlineData("", null, "Light")]
    [InlineData("Light", null, "Light,Switch")]
    [InlineData("Light", null, "")]
    [InlineData("Climate", "Light", "")]
    public void Device_types_the_grant_cannot_be_carried_into_refuse_the_approval(
        string granted, string? installed, string candidate)
    {
        var act = () => AutoUpdateApprovedGrant.DeviceTypes(Split(granted), Typed(installed), Typed(candidate)!);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be(AutoUpdateApprovedGrant.DeviceTypesNeedChoiceReason);
    }


    [Theory]
    [InlineData("", "", "", "*")]
    [InlineData("", "", "Light,Switch", "Light,Switch")]
    [InlineData("Light", "", "", "Light")]
    [InlineData("Light", "", "Light,Switch", "Light")]
    [InlineData("Light", "", "Switch", "")]
    [InlineData("Light", "Light,Switch", "", "Light")]
    [InlineData("Light,Climate", "Light,Switch", "", "Light")]
    [InlineData("", "Light", "Light,Switch", "")]
    [InlineData("Climate", "Light", "Light,Climate", "")]
    public void An_unattended_update_runs_with_at_most_the_device_types_the_installed_release_was_granted(
        string granted, string? installed, string candidate, string expectedScope)
    {
        var candidateRequest = Typed(candidate)!;

        var carried = AutoUpdateApprovedGrant.UnattendedDeviceTypes(Split(granted), Typed(installed), candidateRequest);

        carried.Should().NotBeNull();
        Scope(PluginRepositoryService.DeriveEffectiveGrant(candidateRequest, null, carried!.ToList()).DeviceTypes, candidateRequest)
            .Should().Be(expectedScope);
    }

    [Theory]
    [InlineData("", "Light,Switch", "")]
    [InlineData("Climate", "Light", "")]
    [InlineData("", null, "")]
    [InlineData("", null, "Light")]
    [InlineData("Light", null, "")]
    [InlineData("Light", null, "Light,Switch")]
    public void An_unattended_update_that_cannot_keep_the_granted_device_types_needs_the_owners_choice(
        string granted, string? installed, string candidate)
    {
        AutoUpdateApprovedGrant.UnattendedDeviceTypes(Split(granted), Typed(installed), Typed(candidate)!)
            .Should().BeNull();
    }

    private static string Scope(IReadOnlyList<string> storedTypes, PluginManifestPermissions requested)
    {
        var scope = PluginDeviceTypeScope.Clamp(storedTypes, requested.DeviceTypeNames);
        return scope.IsAllTypes ? "*" : string.Join(",", scope.ToNames().Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("", null, "")]
    [InlineData("", "Light,Switch", "")]
    public void Device_types_of_a_release_that_reaches_no_device_are_carried_as_granted(
        string granted, string? installed, string candidate)
    {
        var candidateRequest = Request(types: candidate);
        var installedRequest = installed is null ? null : Request(types: installed);

        AutoUpdateApprovedGrant.UnattendedDeviceTypes(Split(granted), installedRequest, candidateRequest)
            .Should().BeEquivalentTo(Split(granted));
        AutoUpdateApprovedGrant.DeviceTypes(Split(granted), installedRequest, candidateRequest)
            .Should().BeEquivalentTo(Split(granted));
    }

    [Theory]
    [InlineData("Light", "Light,Switch", "Light,Switch,Climate")]
    [InlineData("Light,Switch", "Light,Switch", "")]
    [InlineData("", "Light", "Light,Switch")]
    [InlineData("Light", "", "Light,Switch")]
    [InlineData("", "", "")]
    public void An_approval_widens_the_unattended_carry_only_by_the_candidates_new_request(
        string granted, string installed, string candidate)
    {
        var installedRequest = Typed(installed)!;
        var candidateRequest = Typed(candidate)!;
        var carried = PluginDeviceTypeScope.FromNames(AutoUpdateApprovedGrant.UnattendedDeviceTypes(Split(granted), installedRequest, candidateRequest)!);
        var approved = PluginDeviceTypeScope.FromNames(AutoUpdateApprovedGrant.DeviceTypes(Split(granted), installedRequest, candidateRequest));
        var added = Split(candidate).Except(Split(installed)).ToArray();
        var newRequest = Split(candidate).Length > 0 && added.Length == 0
            ? PluginDeviceTypeScope.NoTypes
            : PluginDeviceTypeScope.FromNames(added);

        foreach (var type in Enum.GetValues<Reeve.Contracts.Devices.Canonical.DeviceType>())
        {
            if (!approved.Admits(type.ToString())) continue;
            (carried.Admits(type.ToString()) || (Split(installed).Length > 0 && newRequest.Admits(type.ToString())))
                .Should().BeTrue($"{type} is neither carried nor newly requested by the candidate");
        }
    }
}
