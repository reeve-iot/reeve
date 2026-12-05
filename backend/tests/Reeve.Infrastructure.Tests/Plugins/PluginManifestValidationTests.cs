using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManifestValidationTests
{
    [Fact]
    public void Validate_returns_no_errors_for_valid_factory()
    {
        var factory = new StubPluginFactory("my-plugin", "My Plugin", []);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_returns_error_for_empty_PluginTypeId()
    {
        var factory = new StubPluginFactory("", "My Plugin", []);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("PluginTypeId"));
    }

    [Fact]
    public void Validate_returns_error_for_whitespace_PluginTypeId()
    {
        var factory = new StubPluginFactory("   ", "My Plugin", []);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("PluginTypeId"));
    }

    [Fact]
    public void Validate_returns_error_for_empty_DisplayName()
    {
        var factory = new StubPluginFactory("my-plugin", "", []);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("DisplayName"));
    }

    [Fact]
    public void Validate_returns_error_for_config_field_with_empty_name()
    {
        var badField = new PluginConfigField("", "Label", PluginConfigFieldType.Text, false, false, null, null);
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [badField]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("Name"));
    }

    [Fact]
    public void Validate_accumulates_multiple_errors()
    {
        var badField = new PluginConfigField("", "Label", PluginConfigFieldType.Text, false, false, null, null);
        var factory = new StubPluginFactory("", "", [badField]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().HaveCount(3);
    }

    [Fact]
    public void Validate_accepts_factory_with_valid_config_fields()
    {
        var field = new PluginConfigField("apiKey", "API Key", PluginConfigFieldType.Password, true, true, null, null);
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [field]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_returns_error_for_duplicate_config_field_names()
    {
        var field1 = new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null);
        var field2 = new PluginConfigField("host", "Host (duplicate)", PluginConfigFieldType.Text, false, false, null, null);
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [field1, field2]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("host"));
    }

    [Fact]
    public void Validate_duplicate_check_is_case_insensitive()
    {
        var field1 = new PluginConfigField("Host", "Host", PluginConfigFieldType.Text, true, false, null, null);
        var field2 = new PluginConfigField("host", "Host lower", PluginConfigFieldType.Text, false, false, null, null);
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [field1, field2]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("host"));
    }

    [Fact]
    public void Validate_accepts_factory_with_multiple_distinct_field_names()
    {
        var fields = new[]
        {
            new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("port", "Port", PluginConfigFieldType.Integer, true, false, "1883", null),
            new PluginConfigField("token", "Token", PluginConfigFieldType.Password, true, true, null, null),
        };
        var factory = new StubPluginFactory("my-plugin", "My Plugin", fields);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_accepts_typeless_matcher_with_non_empty_criteria()
    {
        var matcher = new PluginDiscoveryMatcher("", new Dictionary<string, string> { ["oui"] = "AABBCC" });
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [], [matcher]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_returns_error_for_matcher_with_unknown_type()
    {
        var matcher = new PluginDiscoveryMatcher("unknown-protocol", new Dictionary<string, string> { ["serviceType"] = "_esp._tcp.local" });
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [], [matcher]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("discoveryMatchers[0]") && e.Contains("unknown-protocol"));
    }

    [Fact]
    public void Validate_returns_error_for_matcher_with_snmp_type()
    {
        var matcher = new PluginDiscoveryMatcher("snmp", new Dictionary<string, string> { ["oid"] = "1.3.6.1.2.1.1" });
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [], [matcher]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e =>
            e.Contains("discoveryMatchers[0]") &&
            e.Contains("snmp"),
            because: "manifest with type='snmp' must fail validation with error pointing at matcher index 0");
    }

    [Theory]
    [InlineData("ssdp")]
    [InlineData("usb")]
    [InlineData("ble")]
    [InlineData("dhcp")]
    public void Validate_accepts_all_four_new_pm_d7_matcher_types(string type)
    {
        var criteria = new Dictionary<string, string> { ["vendor"] = "test" };
        var matcher = new PluginDiscoveryMatcher(type, criteria);
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [], [matcher]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().BeEmpty(because: $"'{type}' is a known matcher type and must be accepted");
    }

    [Fact]
    public void Validate_returns_error_for_matcher_with_empty_criteria()
    {
        var matcher = new PluginDiscoveryMatcher("mdns", new Dictionary<string, string>());
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [], [matcher]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("discoveryMatchers[0]") && e.Contains("criteria"));
    }

    [Fact]
    public void Validate_accepts_valid_mdns_matcher()
    {
        var matcher = new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["serviceType"] = "_esphomelib._tcp.local" });
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [], [matcher]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_references_correct_matcher_index_in_error()
    {
        var validMatcher = new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["serviceType"] = "_esp._tcp.local" });
        var invalidMatcher = new PluginDiscoveryMatcher("snmp", new Dictionary<string, string> { ["serviceType"] = "_esp._tcp.local" });
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [], [validMatcher, invalidMatcher]);

        var errors = FactoryValidation.Validate(factory);

        errors.Should().ContainSingle(e => e.Contains("discoveryMatchers[1]"));
    }

    [Fact]
    public void Validate_accepts_known_declared_permissions_and_device_types()
    {
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [],
            requestedPermissions: [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
            requestedDeviceTypes: ["Light", "Climate"],
            requestedHosts: ["*"]);

        FactoryValidation.Validate(factory).Should().BeEmpty();
    }

    [Fact]
    public void Validate_rejects_an_unknown_declared_permission_code()
    {
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [],
            requestedPermissions: [PluginPermissions.DevicesRead, "devices.manage"]);

        FactoryValidation.Validate(factory)
            .Should().ContainSingle(e => e.Contains("devices.manage") && e.Contains("unknown permission code"));
    }

    [Fact]
    public void Validate_rejects_a_factory_that_requests_mqtt_outbound_as_an_unknown_code()
    {
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [],
            requestedPermissions: [PluginPermissions.Settings, "mqtt.outbound"]);

        FactoryValidation.Validate(factory)
            .Should().ContainSingle(e => e.Contains("mqtt.outbound") && e.Contains("unknown permission code"));
    }

    [Fact]
    public void Validate_rejects_an_unknown_declared_device_type()
    {
        var factory = new StubPluginFactory("my-plugin", "My Plugin", [],
            requestedDeviceTypes: ["Light", "Thermostat"]);

        FactoryValidation.Validate(factory)
            .Should().ContainSingle(e => e.Contains("Thermostat") && e.Contains("device-type"));
    }

    private static PluginConfigField Field(string name) =>
        new(name, "Label", PluginConfigFieldType.Text, false, false, null, null);

    private static PluginDiscoveryMatcher Matcher(string type, params (string Key, string Value)[] criteria) =>
        new(type, criteria.ToDictionary(pair => pair.Key, pair => pair.Value));

    private sealed class StubPluginFactory(
        string pluginTypeId,
        string displayName,
        IReadOnlyCollection<PluginConfigField> schema,
        IReadOnlyList<PluginDiscoveryMatcher>? matchers = null,
        IReadOnlyList<string>? requestedPermissions = null,
        IReadOnlyList<string>? requestedDeviceTypes = null,
        IReadOnlyList<string>? requestedHosts = null) : IPluginFactory
    {
        public string PluginTypeId => pluginTypeId;
        public string DisplayName => displayName;
        public string Description => "Stub";
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => schema;
        public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => matchers ?? [];
        public IReadOnlyList<string> RequestedPermissions => requestedPermissions ?? [];
        public IReadOnlyList<string> RequestedDeviceTypes => requestedDeviceTypes ?? [];
        public IReadOnlyList<string> RequestedHosts => requestedHosts ?? [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
            => throw new NotSupportedException();
    }
}
