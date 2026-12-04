using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginConfigHostTokenTests
{
    private static readonly PluginConfigField[] Schema =
    [
        new("OnvifHost", "ONVIF address", PluginConfigFieldType.Text, false, false, null, null),
        new("BrokerUrl", "Broker URL", PluginConfigFieldType.Password, false, true, null, null),
        new("OnvifPort", "ONVIF port", PluginConfigFieldType.Integer, false, false, null, null),
        new("Notes", "Notes", PluginConfigFieldType.LargeText, false, false, null, null),
    ];

    private static PluginRepositoryService.ManifestDocument ParseHosts(params string[] hosts)
    {
        var hostsJson = string.Join(",", hosts.Select(h => System.Text.Json.JsonSerializer.Serialize(h)));
        return PluginRepositoryService.ParseManifest($$"""
        {
          "pluginTypeId": "acme.camera",
          "version": "1.0.0",
          "displayName": "Acme Camera",
          "dllAssetName": "Acme.Camera.dll",
          "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
          "permissions": ["http.outbound"],
          "hosts": [{{hostsJson}}]
        }
        """);
    }

    private static IPluginFactory Factory(string[] hosts)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns("acme.camera");
        factory.DisplayName.Returns("Acme Camera");
        factory.ConfigurationSchema.Returns(Schema);
        factory.DiscoveryMatchers.Returns(Array.Empty<PluginDiscoveryMatcher>());
        factory.RequestedPermissions.Returns([PluginPermissions.HttpOutbound]);
        factory.RequestedDeviceTypes.Returns(Array.Empty<string>());
        factory.RequestedHosts.Returns(hosts);
        return factory;
    }

    [Fact]
    public void Every_token_the_sdk_helper_builds_parses_back_to_its_field_and_mode_and_passes_the_install_rule()
    {
        foreach (var mode in Enum.GetValues<PluginConfigHostMode>())
        {
            var token = PluginHostTokens.FromConfig("OnvifHost", mode);

            PluginConfigHostToken.TryParse(token, out var parsed, out _).Should().BeTrue(token);
            parsed.Should().Be(new PluginConfigHostToken("OnvifHost", mode));
            ParseHosts(token).Permissions.Hosts.Should().Equal(token);
            PluginConfigHostToken.FieldFaults([token], Schema).Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("Onvif Host")]
    [InlineData("Onvif:Host")]
    public void The_sdk_helper_refuses_a_field_name_no_token_can_carry(string key)
    {
        var build = () => PluginHostTokens.FromConfig(key, PluginConfigHostMode.Host);

        build.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("key");
    }

    [Theory]
    [InlineData(PluginConfigHostMode.Host, false)]
    [InlineData((PluginConfigHostMode)2, true)]
    [InlineData((PluginConfigHostMode)99, true)]
    public void The_sdk_helper_refuses_a_mode_it_does_not_define(PluginConfigHostMode mode, bool refused)
    {
        var build = () => PluginHostTokens.FromConfig("OnvifHost", mode);

        if (refused) build.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("mode");
        else build.Should().NotThrow();
    }

    [Theory]
    [InlineData("config:OnvifHost:host", "OnvifHost", PluginConfigHostMode.Host)]
    [InlineData("config:BrokerUrl:url", "BrokerUrl", PluginConfigHostMode.Url)]
    [InlineData("  config:onvif_host-2.v:host ", "onvif_host-2.v", PluginConfigHostMode.Host)]
    public void A_well_formed_token_parses_and_the_manifest_keeps_it_as_written(string token, string key, PluginConfigHostMode mode)
    {
        PluginConfigHostToken.TryParse(token, out var parsed, out _).Should().BeTrue();
        parsed.Should().Be(new PluginConfigHostToken(key, mode));

        ParseHosts(token, "api.example.com").Permissions.Hosts.Should().Equal(token.Trim(), "api.example.com");
    }

    [Theory]
    [InlineData("config:", PluginConfigHostTokenFault.Malformed)]
    [InlineData("config::host", PluginConfigHostTokenFault.Malformed)]
    [InlineData("config:OnvifHost", PluginConfigHostTokenFault.Malformed)]
    [InlineData("config:1883", PluginConfigHostTokenFault.Malformed)]
    [InlineData("config:OnvifHost:host:8899", PluginConfigHostTokenFault.Malformed)]
    [InlineData("config:Onvif Host:host", PluginConfigHostTokenFault.Malformed)]
    [InlineData("config:Onvif/Host:host", PluginConfigHostTokenFault.Malformed)]
    [InlineData("Config:OnvifHost:host", PluginConfigHostTokenFault.Malformed)]
    [InlineData("config:OnvifHost:ip", PluginConfigHostTokenFault.UnknownMode)]
    [InlineData("config:OnvifHost:HOST", PluginConfigHostTokenFault.UnknownMode)]
    [InlineData("config:OnvifHost:", PluginConfigHostTokenFault.UnknownMode)]
    public void A_malformed_token_or_unknown_mode_is_refused_as_an_invalid_manifest(string token, PluginConfigHostTokenFault expected)
    {
        PluginConfigHostToken.TryParse(token, out _, out var fault).Should().BeFalse();
        fault.Should().Be(expected);

        var parse = () => ParseHosts(token);
        parse.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
        PluginManifestValidator.Validate(Factory([token])).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("192.168.1.20:8443", true)]
    [InlineData("10.0.0.1:*", true)]
    [InlineData("192.168.1.20.", true)]
    [InlineData("0x7f.1", true)]
    [InlineData("3232235796", true)]
    [InlineData("fd00::20", true)]
    [InlineData("[fd00::20]", true)]
    [InlineData("[fd00::20]:8443", true)]
    [InlineData("::ffff:192.168.1.20", true)]
    [InlineData("[::ffff:192.168.1.20]:443", true)]
    [InlineData("\uFF11\uFF19\uFF12.\uFF11\uFF16\uFF18.\uFF11.\uFF12\uFF10", true)]
    [InlineData("\uFF11\uFF19\uFF12\uFF0E\uFF11\uFF16\uFF18\uFF0E\uFF11\uFF0E\uFF12\uFF10:8443", true)]
    [InlineData("192\u3002168\u30021\u300220", true)]
    [InlineData("api.example.com", false)]
    [InlineData("api.example.com:8443", false)]
    [InlineData("*.example.com", false)]
    [InlineData("**.example.com", false)]
    [InlineData("1password.example.com", false)]
    [InlineData("bücher.example", false)]
    public void A_fixed_host_that_names_an_ip_address_is_refused_as_an_invalid_manifest(string host, bool refused)
    {
        var parse = () => ParseHosts(host);

        if (refused) parse.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
        else parse().Permissions.Hosts.Should().Equal(host);
    }

    [Fact]
    public void An_installed_plugin_with_a_fixed_ipv4_host_keeps_loading_and_matching_that_address_while_a_new_install_is_refused()
    {
        const string manifestJson = """
        {
          "pluginTypeId": "acme.camera",
          "version": "1.0.0",
          "displayName": "Acme Camera",
          "dllAssetName": "Acme.Camera.dll",
          "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
          "minBackendVersion": "8.9.0",
          "permissions": ["http.outbound"],
          "hosts": ["192.168.1.20"]
        }
        """;
        var directory = Directory.CreateTempSubdirectory("reeve-installed-ip-host-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, InstalledPluginManifest.FileName), manifestJson);

            var installed = InstalledPluginManifest.TryRead(directory.FullName);

            installed.Should().NotBeNull();
            installed!.Permissions.Hosts.Should().Equal("192.168.1.20");
            PluginManifestValidator.Validate(Factory(["192.168.1.20"]), manifestHosts: installed.Permissions.Hosts).Should().BeEmpty();
            var egress = PluginEgressScope.FromGrant(PluginHostScope.FromTokens(installed.Permissions.Hosts));
            egress.Admits("192.168.1.20", 80).Should().BeTrue();
            egress.Admits("192.168.1.21", 80).Should().BeFalse();
            var install = () => PluginRepositoryService.ParseManifest(manifestJson);
            install.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("*", "config:OnvifHost:host")]
    [InlineData("config:OnvifHost:host", "*")]
    public void The_any_host_token_mixed_with_a_config_token_is_refused(string first, string second)
    {
        var parse = () => ParseHosts(first, second);
        parse.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
        PluginManifestValidator.Validate(Factory([first, second])).Should().HaveCount(1);
    }

    [Theory]
    [InlineData("config:onvifhost:host", false)]
    [InlineData("config:OnvifHost:host", true)]
    [InlineData("config:OnvifHost:url", false)]
    [InlineData("config:onvifhost:url", false)]
    [InlineData("config:BrokerUrl:url", true)]
    public void A_field_named_twice_in_different_case_or_read_in_both_modes_is_refused(string second, bool accepted)
    {
        var parse = () => ParseHosts("config:OnvifHost:host", second);
        if (accepted)
            parse().Permissions.Hosts.Should().OnlyHaveUniqueItems().And.Contain("config:OnvifHost:host");
        else
            parse.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
    }

    [Theory]
    [InlineData("config:OnvifHost:host", "config:BrokerUrl:url", PluginConfigHostTokenFault.None)]
    [InlineData("config:OnvifHost:host", "config:onvifhost:url", PluginConfigHostTokenFault.ConflictingModes)]
    public void A_built_factory_that_reads_one_field_in_both_modes_is_refused(string first, string second, PluginConfigHostTokenFault expected)
    {
        PluginConfigHostTokenFault[] faults = expected == PluginConfigHostTokenFault.None ? [] : [expected];
        PluginConfigHostToken.FactoryFaults(Factory([first]), [second]).Select(f => f.Code).Should().Equal(faults);
        PluginConfigHostToken.FieldFaults([first, second], Schema).Select(f => f.Code).Should().Equal(faults);
    }

    [Theory]
    [InlineData("config:OnvifHost:host", PluginConfigHostTokenFault.None)]
    [InlineData("config:onvifhost:url", PluginConfigHostTokenFault.None)]
    [InlineData("config:BrokerUrl:url", PluginConfigHostTokenFault.None)]
    [InlineData("config:Missing:host", PluginConfigHostTokenFault.UndeclaredField)]
    [InlineData("config:OnvifPort:host", PluginConfigHostTokenFault.UnsupportedFieldType)]
    [InlineData("config:Notes:url", PluginConfigHostTokenFault.UnsupportedFieldType)]
    public void The_token_must_name_a_declared_text_or_password_field(string token, PluginConfigHostTokenFault expected)
    {
        PluginConfigHostTokenFault[] faults = expected == PluginConfigHostTokenFault.None ? [] : [expected];
        PluginConfigHostToken.FactoryFaults(Factory([token]), null).Select(f => f.Code).Should().Equal(faults);
        PluginConfigHostToken.FactoryFaults(Factory(["api.example.com"]), [token]).Select(f => f.Code)
            .Should().Equal(faults, "a native manifest's hosts are checked against the loaded factory's schema");
        PluginManifestValidator.Validate(Factory(["api.example.com"]), manifestHosts: [token]).Should().HaveCount(faults.Length);
    }

    private static PluginFactoryDescriptor Described(string[] hosts) =>
        new("Acme Camera", "Acme Camera", PluginCategory.Input, Schema, [], [PluginPermissions.HttpOutbound], [], hosts, false);

    [Theory]
    [InlineData("config:OnvifHost:host", PluginConfigHostTokenFault.None)]
    [InlineData("config:onvifhost:url", PluginConfigHostTokenFault.None)]
    [InlineData("config:Missing:host", PluginConfigHostTokenFault.UndeclaredField)]
    [InlineData("config:OnvifPort:host", PluginConfigHostTokenFault.UnsupportedFieldType)]
    [InlineData("config:Notes:url", PluginConfigHostTokenFault.UnsupportedFieldType)]
    public void A_described_factory_is_checked_as_the_live_one_is(string token, PluginConfigHostTokenFault expected)
    {
        PluginConfigHostTokenFault[] faults = expected == PluginConfigHostTokenFault.None ? [] : [expected];

        PluginConfigHostToken.DeclaredFaults(Described([token]), "acme.camera", null).Select(f => f.Code).Should().Equal(faults);
        PluginConfigHostToken.DeclaredFaults(Described(["api.example.com"]), "acme.camera", [token]).Select(f => f.Code).Should().Equal(faults);
        PluginConfigHostToken.DeclaredFaults(Described([token]), "acme.camera", null).Select(f => f.Message)
            .Should().Equal(PluginConfigHostToken.FactoryFaults(Factory([token]), null).Select(f => f.Message));
    }

    [Fact]
    public void A_described_factory_that_reads_one_field_in_both_modes_is_refused()
    {
        PluginConfigHostToken.DeclaredFaults(Described(["config:OnvifHost:host"]), "acme.camera", ["config:onvifhost:url"])
            .Select(f => f.Code).Should().Equal(PluginConfigHostTokenFault.ConflictingModes);
    }

    [Fact]
    public void A_described_factory_with_two_fields_named_alike_cannot_back_a_token()
    {
        var twins = Described(["config:Twin:host"]) with
        {
            ConfigurationSchema =
            [
                new("Twin", "Twin", PluginConfigFieldType.Text, false, false, null, null),
                new("TWIN", "TWIN", PluginConfigFieldType.Text, false, false, null, null),
            ],
        };

        PluginConfigHostToken.DeclaredFaults(twins, "acme.camera", null).Select(f => f.Code)
            .Should().Equal(PluginConfigHostTokenFault.AmbiguousField);
    }

    [Fact]
    public void A_declaration_without_a_factory_backs_no_token()
    {
        var faults = PluginConfigHostToken.DeclaredFaults(null, "acme.camera", ["config:OnvifHost:host"]);

        faults.Should().ContainSingle().Which.Should().Be(PluginConfigHostFault.NoFactoryFor("acme.camera"));
    }

    [Theory]
    [InlineData("config:OnvifHost:host", true)]
    [InlineData("config:Missing:host", false)]
    public async Task The_wasm_gate_checks_manifest_tokens_against_the_described_schema(string token, bool accepted)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ConfigHostGate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
                {
                  "pluginTypeId": "wasm-camera",
                  "version": "1.0.0",
                  "displayName": "Wasm",
                  "loader": "wasm",
                  "moduleAssetName": "camera.wasm",
                  "abiVersion": "1.0.0",
                  "permissions": ["http.outbound"],
                  "hosts": ["{{token}}"],
                  "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
                }
                """);
            File.WriteAllBytes(Path.Combine(dir, "camera.wasm"), [0x00, 0x61, 0x73, 0x6D]);
            var runtime = Substitute.For<IWasmRuntime>();
            var module = Substitute.For<IWasmModule>();
            runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
            runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
                new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink, ConfigSchema: Schema,
                    RequestedPermissions: ["http.outbound"])));

            var gate = await WasmManifestGate.EvaluateAsync(
                InstalledPluginManifest.TryRead(dir)!, runtime, requireSignature: false, NullLogger.Instance, CancellationToken.None);

            gate.Passed.Should().Be(accepted);
            gate.DeclineReason.Should().Be(accepted ? null : "invalid_manifest");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("config:Addr:host", PluginConfigHostTokenFault.None)]
    [InlineData("config:addr:url", PluginConfigHostTokenFault.None)]
    [InlineData("config:Secret:url", PluginConfigHostTokenFault.None)]
    [InlineData("config:Choice:host", PluginConfigHostTokenFault.UnsupportedFieldType)]
    [InlineData("config:Count:host", PluginConfigHostTokenFault.UnsupportedFieldType)]
    [InlineData("config:Dup:host", PluginConfigHostTokenFault.AmbiguousField)]
    [InlineData("config:Missing:host", PluginConfigHostTokenFault.UndeclaredField)]
    public async Task A_described_wasm_schema_admits_only_a_single_text_or_password_field(string token, PluginConfigHostTokenFault expected)
    {
        var descriptor = WasmDescriptorJson.Parse("""
            {
              "schemaVersion": "1.0.0",
              "kind": "notificationsink",
              "configSchema": [
                { "name": "Addr", "type": "text" },
                { "name": "Secret", "type": "secret", "sensitive": true },
                { "name": "Choice", "type": "select" },
                { "name": "Count", "type": "integer" },
                { "name": "Dup" },
                { "name": "DUP" }
              ]
            }
            """);
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule("staged/camera.wasm", Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(descriptor));

        var faults = await WasmManifestGate.DescribeConfigHostFaultsAsync(
            runtime, "staged/camera.wasm", [token], NullLogger.Instance, CancellationToken.None);

        PluginConfigHostTokenFault[] expectedFaults = expected == PluginConfigHostTokenFault.None ? [] : [expected];
        faults.Select(f => f.Code).Should().Equal(expectedFaults);
        runtime.Received(1).Evict(module);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wasm_module_that_cannot_be_described_is_refused_rather_than_skipped(bool describeThrows)
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule("staged/camera.wasm", Arg.Any<WasmModuleOptions>()).Returns(module);
        if (describeThrows)
            runtime.DescribeAsync(module, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<WasmPluginDescriptor>(new InvalidOperationException("trap")));
        else
            runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
                new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink, ConfigSchema: Schema)));

        var faults = await WasmManifestGate.DescribeConfigHostFaultsAsync(
            runtime, "staged/camera.wasm", ["config:OnvifHost:host"], NullLogger.Instance, CancellationToken.None);

        faults.Select(f => f.Code).Should().Equal(
            describeThrows ? [PluginConfigHostTokenFault.Uninspectable] : Array.Empty<PluginConfigHostTokenFault>());
        runtime.Received(1).Evict(module);
    }

    [Theory]
    [InlineData(new[] { "config:OnvifHost:host" }, new[] { "config:OnvifHost:host" })]
    [InlineData(new[] { "config:OnvifHost:HOST" }, new[] { "config:OnvifHost:host" })]
    [InlineData(new[] { "CONFIG:onvifhost:host" }, new[] { "config:OnvifHost:host" })]
    [InlineData(new[] { "config:OnvifHost:host", "api.example.com" }, new[] { "config:OnvifHost:host", "api.example.com" })]
    [InlineData(new[] { "api.example.com" }, new[] { "api.example.com" })]
    public void A_config_token_is_granted_when_requested_like_any_host(string[] desired, string[] granted)
    {
        var requested = new PluginManifestPermissions(
            [PluginPermissions.HttpOutbound], [], [], ["config:OnvifHost:host", "api.example.com"]);

        PluginGrantValidation.Validate(requested, [PluginPermissions.HttpOutbound], [], desired)
            .Hosts.Should().Equal(granted);
    }

    [Theory]
    [InlineData("config:Other:host")]
    [InlineData("config:OnvifHost:url")]
    [InlineData("other.example.com")]
    public void A_host_the_manifest_did_not_request_is_refused_from_the_grant(string desired)
    {
        var requested = new PluginManifestPermissions(
            [PluginPermissions.HttpOutbound], [], [], ["config:OnvifHost:host", "api.example.com"]);

        var act = () => PluginGrantValidation.Validate(requested, [PluginPermissions.HttpOutbound], [], [desired]);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("https://api.example.com/v1", true)]
    [InlineData("http://config/onvif", false)]
    [InlineData("http://config:8899/onvif", false)]
    [InlineData("http://192.168.1.20:8899/onvif", false)]
    public async Task A_granted_config_token_admits_no_http_host_until_it_is_resolved(string url, bool admitted)
    {
        var inner = new RecordingInner();
        var handler = new PluginEgressAllowlistHandler(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["config:OnvifHost:host", "api.example.com"])), "acme.camera", NullLogger.Instance)
        { InnerHandler = inner };
        using var client = new HttpClient(handler);

        var send = () => client.GetAsync(url);
        if (admitted)
            await send.Should().NotThrowAsync();
        else
            await send.Should().ThrowAsync<PluginEgressNotAllowedException>();
        inner.Calls.Should().Be(admitted ? 1 : 0);
    }

    private sealed class RecordingInner : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
