using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ParseManifestPermissionsTests
{
    private static string Manifest(string extra = "") => $$"""
    {
      "pluginTypeId": "acme.thermostat",
      "version": "1.0.0",
      "displayName": "Acme Thermostat",
      "dllAssetName": "Acme.Thermostat.dll",
      "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
      "capabilities": ["output"]
      {{extra}}
    }
    """;

    private static PluginRepositoryService.ManifestDocument Parse(string extra = "") =>
        PluginRepositoryService.ParseManifest(Manifest(extra));

    [Theory]
    [InlineData("", "permissions")]
    [InlineData("", "required")]
    [InlineData("", "deviceTypes")]
    [InlineData("", "hosts")]
    [InlineData(", \"permissions\": []", "permissions")]
    [InlineData(", \"permissions\": [\"devices.read\"]", "deviceTypes")]
    public void An_absent_axis_yields_an_empty_set(string extra, string axis) =>
        Axis(Parse(extra), axis).Should().BeEmpty();

    private static IReadOnlyList<string> Axis(PluginRepositoryService.ManifestDocument m, string axis) => axis switch
    {
        "permissions" => m.Permissions.Codes,
        "required" => m.Permissions.RequiredCodes,
        "deviceTypes" => m.Permissions.DeviceTypeNames,
        "hosts" => m.Permissions.Hosts,
        _ => throw new ArgumentOutOfRangeException(nameof(axis)),
    };

    [Fact]
    public void All_valid_codes_parse_verbatim()
    {
        var json = """, "permissions": ["devices.read","devices.control","scenes.control","settings","oauth.client","http.outbound","mqtt.outbound","cache","storage","plugins.invoke","users.push","http.endpoints","workloads.deploy","workloads.command","devices.events.write"], "hosts": ["*"]""";
        Parse(json).Permissions.Codes.Should().BeEquivalentTo(Reeve.PluginAbstractions.PluginPermissions.All);
    }

    [Fact]
    public void Unknown_permission_code_is_rejected_and_named()
    {
        var act = () => Parse(""", "permissions": ["devices.read","filesystem.write"]""");
        act.Should().Throw<PluginInstallFailedException>()
            .Which.Message.Should().Contain("filesystem.write");
    }

    [Theory]
    [InlineData("OAuth")]
    [InlineData("DEVICES.READ")]
    public void Miscased_permission_code_is_rejected(string code)
    {
        var act = () => Parse($$""", "permissions": ["{{code}}"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Theory]
    [InlineData(", \"permissions\": [\"cache\",\"cache\",\"cache\"]", "permissions", "cache")]
    [InlineData(", \"permissions\": [\"devices.read\"], \"deviceTypes\": [\"Lock\",\"lock\",\"LOCK\"]", "deviceTypes", "Lock")]
    [InlineData(", \"permissions\": [\"http.outbound\"], \"hosts\": [\"api.spotify.com\",\"api.spotify.com\"]", "hosts", "api.spotify.com")]
    public void Duplicate_entries_dedupe_to_one(string extra, string axis, string expected) =>
        Axis(Parse(extra), axis).Should().ContainSingle().Which.Should().Be(expected);

    [Theory]
    [InlineData(", \"permissions\": \"cache\"")]
    [InlineData(", \"permissions\": [\"devices.read\"], \"deviceTypes\": \"Lock\"")]
    [InlineData(", \"permissions\": [\"http.outbound\"], \"hosts\": \"api.spotify.com\"")]
    public void A_non_array_axis_is_rejected(string extra)
    {
        var act = () => Parse(extra);
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Theory]
    [InlineData(", \"permissions\": [123]")]
    [InlineData(", \"permissions\": [true]")]
    [InlineData(", \"permissions\": [\"devices.read\"], \"deviceTypes\": [6]")]
    [InlineData(", \"permissions\": [\"http.outbound\"], \"hosts\": [6]")]
    public void A_wrong_typed_element_is_rejected(string extra)
    {
        var act = () => Parse(extra);
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Blank_permission_element_is_rejected()
    {
        var act = () => Parse(""", "permissions": ["devices.read",""]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Object_form_with_required_flag_parses()
    {
        var m = Parse(""", "permissions": [{"code":"settings","required":true},"devices.read"]""");
        m.Permissions.Codes.Should().BeEquivalentTo(new[] { "settings", "devices.read" });
        m.Permissions.RequiredCodes.Should().BeEquivalentTo(new[] { "settings" });
    }

    [Fact]
    public void Object_form_required_false_or_absent_is_not_required()
    {
        var m = Parse(""", "permissions": [{"code":"settings","required":false},{"code":"cache"}]""");
        m.Permissions.Codes.Should().BeEquivalentTo(new[] { "settings", "cache" });
        m.Permissions.RequiredCodes.Should().BeEmpty();
    }

    [Fact]
    public void Object_entry_without_code_is_rejected()
    {
        var act = () => Parse(""", "permissions": [{"required":true}]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Oversized_permission_list_is_rejected()
    {
        var many = string.Join(",", Enumerable.Range(0, 200).Select(_ => "\"cache\""));
        var act = () => Parse($$""", "permissions": [{{many}}]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Nested_junk_permission_element_is_rejected()
    {
        var act = () => Parse(""", "permissions": [["cache"]]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void First_party_unknown_code_is_still_rejected()
    {
        var act = () => Parse(""", "permissions": ["totally.bogus"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Manifest_with_unknown_top_level_keys_loads_baseline()
    {
        var m = Parse(""", "futureFeature": {"x": 1}, "anotherUnknown": [1,2,3]""");
        m.Permissions.Should().BeEquivalentTo(Reeve.PluginAbstractions.PluginManifestPermissions.Empty);
    }

    [Fact]
    public void Update_adding_an_unknown_code_is_rejected_at_parse()
    {
        var act = () => Parse(""", "permissions": ["cache","newer.but.unknown"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Known_device_types_parse_with_device_permission()
    {
        var m = Parse(""", "permissions": ["devices.read"], "deviceTypes": ["Climate","Lock"]""");
        m.Permissions.DeviceTypeNames.Should().BeEquivalentTo(new[] { "Climate", "Lock" });
    }

    [Fact]
    public void Device_type_casing_normalizes_to_pascalcase()
    {
        var m = Parse(""", "permissions": ["devices.read"], "deviceTypes": ["climate","LOCK"]""");
        m.Permissions.DeviceTypeNames.Should().BeEquivalentTo(new[] { "Climate", "Lock" });
    }

    [Theory]
    [InlineData("Thermostat")]
    [InlineData("doorbell")]
    public void Unknown_device_type_is_rejected(string type)
    {
        var act = () => Parse($$""", "permissions": ["devices.read"], "deviceTypes": ["{{type}}"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Ordinal_device_type_is_rejected()
    {
        var act = () => Parse(""", "permissions": ["devices.read"], "deviceTypes": ["6"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Coordinator")]
    public void Non_scopable_pseudo_type_is_rejected(string type)
    {
        var act = () => Parse($$""", "permissions": ["devices.read"], "deviceTypes": ["{{type}}"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Device_types_without_a_device_permission_is_rejected()
    {
        var act = () => Parse(""", "permissions": ["cache"], "deviceTypes": ["Climate"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact]
    public void Device_types_with_devices_control_only_is_allowed()
    {
        Parse(""", "permissions": ["devices.control"], "deviceTypes": ["Climate"]""")
            .Permissions.DeviceTypeNames.Should().ContainSingle().Which.Should().Be("Climate");
    }

    [Fact]
    public void mqtt_outbound_satisfies_the_hosts_requirement_on_its_own()
    {
        var parsed = Parse(""", "permissions": ["mqtt.outbound"], "hosts": ["broker.example.test"]""");

        parsed.Permissions.Codes.Should().Contain("mqtt.outbound");
        parsed.Permissions.Hosts.Should().ContainSingle().Which.Should().Be("broker.example.test");
    }

    [Fact]
    public void mqtt_outbound_without_hosts_is_rejected_rather_than_installed_deny_all()
    {
        var act = () => Parse(""", "permissions": ["mqtt.outbound"]""");

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Message.Should().Contain("mqtt.outbound");
    }

    [Theory]
    [InlineData(""", "permissions": ["mqtt"]""")]
    [InlineData(""", "permissions": [{"code":"mqtt","required":true}]""")]
    [InlineData(""", "permissions": ["devices.read","mqtt"]""")]
    [InlineData(""", "permissions": ["mqtt"], "hosts": ["config:Host:host"]""")]
    public void A_manifest_that_requests_the_plain_mqtt_code_is_refused_as_an_unknown_code(string permissions)
    {
        var act = () => Parse(permissions);

        var refused = act.Should().Throw<PluginInstallFailedException>().Which;
        refused.Reason.Should().Be("invalid_manifest");
        refused.Message.Should().Contain("unknown code 'mqtt'");
    }

    [Fact]
    public void A_manifest_that_requests_mqtt_outbound_for_a_broker_the_owner_types_parses()
    {
        var parsed = Parse(""", "minBackendVersion": "8.10.0", "permissions": ["mqtt.outbound"], "hosts": ["config:Host:host"]""");

        parsed.Permissions.Codes.Should().Equal("mqtt.outbound");
        parsed.Permissions.Hosts.Should().Equal("config:Host:host");
    }
}
