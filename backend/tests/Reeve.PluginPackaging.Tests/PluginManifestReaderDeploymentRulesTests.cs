using Xunit;
using AwesomeAssertions;

namespace Reeve.PluginPackaging.Tests;

public sealed class PluginManifestReaderDeploymentRulesTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Wasm(string extra = "") => $$"""
    {
      "pluginTypeId": "acme.thing", "version": "1.0.0", "displayName": "Acme",
      "loader": "wasm", "moduleAssetName": "m.wasm", "abiVersion": "1.0.0", "sha256": "{{Hash}}"{{extra}}
    }
    """;

    [Fact]
    public void A_deployment_the_caller_refuses_is_reported_as_invalid_manifest_with_the_caller_message()
    {
        var rules = new RecordingDeploymentRule { DeploymentRefusal = "deployment refused" };

        var thrown = FluentThrow(() => PluginManifestReader.Read(Wasm(",\"deployment\":{}"), rules.RefuseDeployment));

        thrown.Reason.Should().Be(PluginManifestReasons.InvalidManifest);
        thrown.Message.Should().Be("deployment refused");
    }

    [Fact]
    public void An_accepted_deployment_section_is_returned_as_raw_json_that_outlives_the_read()
    {
        var rules = new RecordingDeploymentRule();

        var document = PluginManifestReader.Read(Wasm(",\"deployment\":{\"a\":1}"), rules.RefuseDeployment);

        rules.Calls.Should().Equal("deployment");
        document.Deployment!.Value.GetProperty("a").GetInt32().Should().Be(1);
    }

    private static PluginManifestException FluentThrow(Action act) =>
        act.Should().Throw<PluginManifestException>().Which;
}
