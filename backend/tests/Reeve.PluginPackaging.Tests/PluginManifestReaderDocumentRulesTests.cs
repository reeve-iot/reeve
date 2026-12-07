using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginPackaging.Tests;

public sealed class PluginManifestReaderDocumentRulesTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Wasm(string abi, string sha = Hash) => $$"""
    {
      "pluginTypeId": "acme.thing", "version": "1.0.0", "displayName": "Acme",
      "loader": "wasm", "moduleAssetName": "m.wasm", "abiVersion": "{{abi}}", "sha256": "{{sha}}"
    }
    """;

    private static string Native(string extra) => $$"""
    {
      "pluginTypeId": "acme.thing", "version": "1.0.0", "displayName": "Acme",
      "dllAssetName": "Acme.dll", "sha256": "{{Hash}}"{{extra}}
    }
    """;

    private static string WithHosts(params string[] hosts) =>
        Native($",\"permissions\":[\"http.outbound\"],\"hosts\":[{string.Join(",", hosts.Select(h => $"\"{h}\""))}]");

    private static PluginManifestException Refusal(string manifest) =>
        FluentAct(() => PluginManifestReader.Read(manifest, new RecordingDeploymentRule().RefuseDeployment));

    private static PluginManifestException FluentAct(Action act) => act.Should().Throw<PluginManifestException>().Which;

    [Theory]
    [InlineData("2.0.0")]
    [InlineData("0.9")]
    [InlineData("one")]
    public void A_wasm_abi_of_another_major_is_refused_as_unsupported(string abi)
    {
        Refusal(Wasm(abi)).Reason.Should().Be(PluginManifestReasons.UnsupportedAbi);
    }

    [Fact]
    public void A_wasm_abi_of_the_current_major_is_accepted()
    {
        PluginManifestReader.Read(Wasm("1.7.3"), new RecordingDeploymentRule().RefuseDeployment).AbiVersion.Should().Be("1.7.3");
    }

    [Fact]
    public void The_abi_is_judged_before_the_sha256_is_checked()
    {
        Refusal(Wasm("2.0.0", "not-a-hash")).Reason.Should().Be(PluginManifestReasons.UnsupportedAbi);
        Refusal(Wasm("1.0.0", "not-a-hash")).Reason.Should().Be(PluginManifestReasons.InvalidSha256);
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("not a host")]
    [InlineData("config:key")]
    [InlineData("config:key:sideways")]
    public void A_hosts_entry_the_host_would_refuse_is_refused_as_invalid_manifest(string token)
    {
        Refusal(WithHosts(token)).Reason.Should().Be(PluginManifestReasons.InvalidManifest);
    }

    [Fact]
    public void A_field_read_as_a_url_and_as_a_host_is_refused()
    {
        Refusal(WithHosts("config:Broker:url", "config:broker:host")).Reason.Should().Be(PluginManifestReasons.InvalidManifest);
    }

    [Fact]
    public void A_config_token_repeated_in_another_case_is_refused()
    {
        Refusal(WithHosts("config:Broker:url", "config:broker:url")).Reason.Should().Be(PluginManifestReasons.InvalidManifest);
    }

    [Fact]
    public void Valid_hosts_entries_are_accepted_and_a_repeated_one_is_listed_once()
    {
        var document = PluginManifestReader.Read(
            WithHosts("example.com", "example.com", "*.example.org:8080", "config:Broker:url"), new RecordingDeploymentRule().RefuseDeployment);

        document.Permissions.Hosts.Should().Equal("example.com", "*.example.org:8080", "config:Broker:url");
    }

    [Fact]
    public void A_hosts_entry_is_refused_before_the_deployment_section_is_offered_to_the_caller()
    {
        var rules = new RecordingDeploymentRule { DeploymentRefusal = "deployment refused" };
        var manifest = Native(",\"permissions\":[\"http.outbound\"],\"hosts\":[\"10.0.0.1\"],\"deployment\":{}");

        var thrown = FluentAct(() => PluginManifestReader.Read(manifest, rules.RefuseDeployment));

        thrown.Message.Should().NotBe("deployment refused");
        rules.Calls.Should().BeEmpty();
    }

    [Fact]
    public void A_deployment_section_is_refused_once_the_hosts_are_valid()
    {
        var rules = new RecordingDeploymentRule { DeploymentRefusal = "deployment refused" };
        var manifest = Native(",\"permissions\":[\"http.outbound\"],\"hosts\":[\"example.com\"],\"deployment\":{}");

        FluentAct(() => PluginManifestReader.Read(manifest, rules.RefuseDeployment)).Message.Should().Be("deployment refused");
    }

    [Fact]
    public void A_declared_factory_that_breaks_a_factory_rule_becomes_the_declared_problem()
    {
        var factory = new PluginFactoryDescriptor("Acme", "Acme", PluginCategory.Input, [], [], [], [], ["api.acme.com"], false);
        var declaration = new PluginDeclaration(PluginDeclarationSchema.Current, factory, new PluginPartsDescriptor([], [], []));
        var manifest = Native($",\"{PluginDeclarationSchema.Member}\":{PluginDeclarations.ToNode(declaration)!.ToJsonString()}");

        var document = PluginManifestReader.Read(manifest, new RecordingDeploymentRule().RefuseDeployment);

        document.Declared.Should().BeNull();
        document.DeclaredProblem.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void A_declared_factory_that_meets_the_rules_is_kept()
    {
        var factory = new PluginFactoryDescriptor("Acme", "Acme", PluginCategory.Input, [], [], [], [], [], false);
        var declaration = new PluginDeclaration(PluginDeclarationSchema.Current, factory, new PluginPartsDescriptor([], [], []));
        var manifest = Native($",\"{PluginDeclarationSchema.Member}\":{PluginDeclarations.ToNode(declaration)!.ToJsonString()}");

        var document = PluginManifestReader.Read(manifest, new RecordingDeploymentRule().RefuseDeployment);

        document.DeclaredProblem.Should().BeNull();
        document.Declared.Should().NotBeNull();
    }

    [Fact]
    public void A_manifest_over_the_size_cap_is_refused_with_its_reason()
    {
        var oversized = Native($",\"padding\":\"{new string('p', (int)PluginManifestLimits.MaxManifestBytes)}\"");

        FluentAct(() => PluginManifestLimits.Refuse(oversized)).Reason.Should().Be(PluginManifestReasons.ManifestTooLarge);
        PluginManifestLimits.Refuse(Native(string.Empty));
    }
}
