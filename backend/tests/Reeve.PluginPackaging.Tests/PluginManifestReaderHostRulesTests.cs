using Xunit;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginPackaging.Tests;

public sealed class PluginManifestReaderHostRulesTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Wasm(string extra = "") => $$"""
    {
      "pluginTypeId": "acme.thing", "version": "1.0.0", "displayName": "Acme",
      "loader": "wasm", "moduleAssetName": "m.wasm", "abiVersion": "9.0", "sha256": "{{Hash}}"{{extra}}
    }
    """;

    private static string Native(string extra) => $$"""
    {
      "pluginTypeId": "acme.thing", "version": "1.0.0", "displayName": "Acme",
      "dllAssetName": "Acme.dll", "sha256": "{{Hash}}"{{extra}}
    }
    """;

    [Fact]
    public void An_abi_the_host_refuses_is_reported_as_unsupported_abi_with_the_host_message()
    {
        var rules = new AcceptingHostRules { AbiRefusal = "host says no" };

        var thrown = FluentThrow(() => PluginManifestReader.Read(Wasm(), rules));

        thrown.Reason.Should().Be(PluginManifestReasons.UnsupportedAbi);
        thrown.Message.Should().Be("host says no");
    }

    [Fact]
    public void The_abi_is_judged_before_the_sha256_is_checked()
    {
        var rules = new AcceptingHostRules { AbiRefusal = "host says no" };
        var manifest = Wasm().Replace(Hash, "not-a-hash");

        FluentThrow(() => PluginManifestReader.Read(manifest, rules)).Reason.Should().Be(PluginManifestReasons.UnsupportedAbi);
        FluentThrow(() => PluginManifestReader.Read(manifest, new AcceptingHostRules())).Reason.Should().Be(PluginManifestReasons.InvalidSha256);
    }

    [Fact]
    public void A_declared_factory_the_host_refuses_becomes_the_declared_problem()
    {
        var rules = new AcceptingHostRules { FactoryRefusal = "factory refused" };
        var factory = new PluginFactoryDescriptor(
            "Acme", "Acme", PluginCategory.Input, [], [], [], [], [], false);
        var declaration = new PluginDeclaration(PluginDeclarationSchema.Current, factory, new PluginPartsDescriptor([], [], []));
        var manifest = Native($",\"{PluginDeclarationSchema.Member}\":{PluginDeclarations.ToNode(declaration)!.ToJsonString()}");

        var document = PluginManifestReader.Read(manifest, rules);

        rules.Calls.Should().Contain("declared");
        document.Declared.Should().BeNull();
        document.DeclaredProblem.Should().Be("factory refused");
    }

    [Fact]
    public void A_wasm_manifest_never_asks_the_host_to_validate_a_factory()
    {
        var rules = new AcceptingHostRules();

        PluginManifestReader.Read(Wasm(), rules);

        rules.Calls.Should().NotContain("declared");
    }

    [Fact]
    public void A_host_token_is_judged_once_and_a_repeated_token_is_listed_once()
    {
        var rules = new AcceptingHostRules();
        var manifest = Native(",\"permissions\":[\"http.outbound\"],\"hosts\":[\"example.com\",\"example.com\"]");

        var document = PluginManifestReader.Read(manifest, rules);

        document.Permissions.Hosts.Should().Equal("example.com");
    }

    [Fact]
    public void A_host_token_refusal_is_reported_as_invalid_manifest_with_the_host_message()
    {
        var rules = new AcceptingHostRules { HostTokenRefusal = "token refused" };
        var manifest = Native(",\"permissions\":[\"http.outbound\"],\"hosts\":[\"example.com\"]");

        var thrown = FluentThrow(() => PluginManifestReader.Read(manifest, rules));

        thrown.Reason.Should().Be(PluginManifestReasons.InvalidManifest);
        thrown.Message.Should().Be("token refused");
    }

    [Fact]
    public void Host_rules_are_asked_in_reading_order_abi_then_hosts_then_deployment()
    {
        var rules = new AcceptingHostRules();
        var manifest = Wasm(",\"permissions\":[\"http.outbound\"],\"hosts\":[\"example.com\"],\"deployment\":{}");

        PluginManifestReader.Read(manifest, rules);

        rules.Calls.Should().Equal("abi", "host", "deployment");
    }

    [Fact]
    public void A_deployment_the_host_refuses_is_reported_as_invalid_manifest_with_the_host_message()
    {
        var rules = new AcceptingHostRules { DeploymentRefusal = "deployment refused" };

        var thrown = FluentThrow(() => PluginManifestReader.Read(Wasm(",\"deployment\":{}"), rules));

        thrown.Reason.Should().Be(PluginManifestReasons.InvalidManifest);
        thrown.Message.Should().Be("deployment refused");
    }

    [Fact]
    public void An_accepted_deployment_section_is_returned_as_raw_json_that_outlives_the_read()
    {
        var document = PluginManifestReader.Read(Wasm(",\"deployment\":{\"a\":1}"), new AcceptingHostRules());

        document.Deployment!.Value.GetProperty("a").GetInt32().Should().Be(1);
    }

    private static PluginManifestException FluentThrow(Action act) =>
        act.Should().Throw<PluginManifestException>().Which;
}
