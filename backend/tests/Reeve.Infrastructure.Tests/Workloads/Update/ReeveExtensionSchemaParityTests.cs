using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.PluginDev;
using CorvusSchema = Corvus.Text.Json.Validator.JsonSchema;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Workloads.Core;
using Reeve.Workloads.Manifest;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class ReeveExtensionSchemaParityTests
{
    private const string GoodDigest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";
    private const string ContainerHealth = """{ "mode": "container" }""";
    private const string GoodReeve = """{ "protocol": { "version": "1", "minSupported": "1" } }""";

    private static readonly string SchemaPath =
        Path.Combine(AppContext.BaseDirectory, "Workloads", "Update", "reeve-extension.schema.json");

    private static readonly Lazy<CorvusSchema> Schema = new(() => SchemaEvaluator.BuildFromFile(SchemaPath));

    private static readonly string[] NamespaceCases =
    [
        """{ "protocol": { "version": "1", "minSupported": "1" } }""",
        """{ "protocol": { "version": "1.2", "minSupported": "1.0" } }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": "2" }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": null }""",
        """{ }""",
        """{ "protocol": null }""",
        """{ "protocol": "1" }""",
        """{ "protocol": { "version": "1" } }""",
        """{ "protocol": { "minSupported": "1" } }""",
        """{ "protocol": { "version": "", "minSupported": "1" } }""",
        """{ "protocol": { "version": "1", "minSupported": "" } }""",
        """{ "protocol": { "version": 1, "minSupported": "1" } }""",
        """{ "protocol": { "version": "1.0-beta", "minSupported": "1" } }""",
        """{ "protocol": { "version": "1", "minSupported": "99999999999999999999" } }""",
        """{ "protocol": { "version": "1", "minSupported": "1", "floor": "1" } }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": "" }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": "1.2" }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": 2 }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": "1234567890" }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "adapterType": "matter" }""",
        """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchemaa": "2" }""",
    ];

    private static readonly string[] HealthCases =
    [
        """{ "mode": "container" }""",
        """{ "mode": "http", "http": { "port": 8080 } }""",
        """{ "mode": "adapter-session" }""",
        """{ "mode": "adapter-session", "heartbeatSeconds": 45 }""",
        """{ "mode": "adaptersession" }""",
        """{ "mode": "adapter_session" }""",
        """{ "mode": "Container" }""",
        """{ "mode": "session" }""",
        """{ "mode": "" }""",
        """{ "mode": "   " }""",
        """{ "mode": 1 }""",
    ];

    public static TheoryData<string, string> Corpus()
    {
        var data = new TheoryData<string, string>();
        foreach (var reeve in NamespaceCases)
        {
            data.Add(reeve, ContainerHealth);
        }

        foreach (var health in HealthCases)
        {
            data.Add(GoodReeve, health);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void The_published_overlay_and_the_validator_agree_on_every_case(string reeveJson, string healthJson)
    {
        SchemaAccepts(reeveJson, healthJson).Should().Be(
            ValidatorAccepts(reeveJson, healthJson),
            "reeve-extension.schema.json is what a plugin repo's CI runs; a case only one of them rejects is a "
            + "release that goes green and then fails at install (or the reverse). Case: {0} / {1}",
            reeveJson,
            healthJson);
    }

    [Theory]
    [InlineData("""{ "protocol": { "version": "1", "minSupported": "2" } }""", ContainerHealth)]
    [InlineData(GoodReeve, """{ "mode": "http" }""")]
    public void The_rules_no_schema_can_express_are_named_rather_than_left_as_drift(string reeveJson, string healthJson)
    {
        SchemaAccepts(reeveJson, healthJson).Should().BeTrue();
        ValidatorAccepts(reeveJson, healthJson).Should().BeFalse();
    }

    [Fact]
    public void Both_authorities_require_the_namespace_itself()
    {
        SchemaAccepts(reeveJson: null, ContainerHealth).Should().BeFalse();
        ValidatorAccepts(reeveJson: null, ContainerHealth).Should().BeFalse();
    }

    [Fact]
    public void Both_authorities_actually_reject_something_in_this_corpus()
    {
        var cases = Corpus().Select(row => (row.Data.Item1, row.Data.Item2)).ToList();

        cases.Where(c => !SchemaAccepts(c.Item1, c.Item2)).Should().HaveCountGreaterThan(12);
        cases.Where(c => !ValidatorAccepts(c.Item1, c.Item2)).Should().HaveCountGreaterThan(12);
    }

    private static bool SchemaAccepts(string? reeveJson, string healthJson)
    {
        using var instance = JsonDocument.Parse(Manifest(reeveJson, healthJson));
        return Schema.Value.Evaluate(instance.RootElement).IsValid;
    }

    private static bool ValidatorAccepts(string? reeveJson, string healthJson)
    {
        using var doc = JsonDocument.Parse(Manifest(reeveJson, healthJson));
        DeploymentManifestParser.Parse(doc.RootElement, ReeveManifestExtensionValidator.Registered, out var errors);
        return errors.Count == 0;
    }

    private static string Manifest(string? reeveJson, string healthJson)
    {
        var extensions = reeveJson is null ? "{ }" : $$"""{ "reeve": {{reeveJson}} }""";
        return $$"""
            {
              "schemaVersion": 1,
              "workloads": [
                {
                  "id": "adapter",
                  "displayName": "Adapter",
                  "image": { "ref": "registry.example.com/reeve/adapter", "digest": "{{GoodDigest}}" },
                  "kind": "service",
                  "health": {{healthJson}},
                  "extensions": {{extensions}}
                }
              ]
            }
            """;
    }
}
