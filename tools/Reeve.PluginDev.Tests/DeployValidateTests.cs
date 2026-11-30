using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginDev;

namespace Reeve.PluginDev.Tests;

public sealed class DeployValidateTests
{
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "fixtures");
    private static readonly string SchemaPath = Path.Combine(AppContext.BaseDirectory, "deployment.schema.json");

    private static readonly Microsoft.Extensions.Logging.ILogger NullLog =
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    [Fact]
    public void Embedded_schema_matches_the_published_schema_file_byte_for_byte()
    {
        var embedded = EmbeddedSchema.Read();
        var onDisk = File.ReadAllText(SchemaPath);
        embedded.Should().Be(onDisk, "the tool must embed the exact published schema, never a stale copy");
    }

    [Theory]
    [InlineData("deployment-bluetooth.json")]
    [InlineData("deployment-matter.json")]
    [InlineData("deployment-zwave.json")]
    [InlineData("deployment-http-health-example.json")]
    public void A_valid_manifest_passes_the_published_schema(string fixture)
    {
        var section = DeployManifestLoader.Load(Path.Combine(FixtureDir, fixture));
        DeployCommand.ValidateDeploymentAgainstSchema(section.Element).IsValid
            .Should().BeTrue($"'{fixture}' is an example — it must pass the published schema");
    }

    [Fact]
    public void A_manifest_with_a_bad_digest_fails_the_schema_with_a_pattern_error()
    {
        const string invalid = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "latest" },
          "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using var doc = JsonDocument.Parse(invalid);
        var result = DeployCommand.ValidateDeploymentAgainstSchema(doc.RootElement);

        result.IsValid.Should().BeFalse("the digest must match the sha256 pattern");
        result.Failures.Should().Contain(f => f.Contains("/image/digest") && f.Contains("pattern"),
            "the failure must point at the digest with the pattern keyword");
    }

    [Fact]
    public void A_manifest_with_a_trailing_newline_in_an_image_reference_fails_the_schema()
    {
        const string invalid = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "registry.example/image\n", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using var doc = JsonDocument.Parse(invalid);
        var result = DeployCommand.ValidateDeploymentAgainstSchema(doc.RootElement);

        result.IsValid.Should().BeFalse("the image reference pattern must reject a trailing newline");
        result.Failures.Should().Contain(f => f.Contains("/image/ref") && f.Contains("pattern"));
        result.Failures.Should().NotContain(f => f.Contains(@"\z"), "the author-facing error must show the schema's original pattern");
    }

    [Fact]
    public void A_pattern_member_inside_const_is_data_not_a_keyword()
    {
        const string schema = """{"const":{"pattern":"literal$"}}""";
        const string manifest = """{"pattern":"literal$"}""";
        var schemaPath = WriteTemp(schema);
        using var document = JsonDocument.Parse(manifest);

        DeployCommand.ValidateDeploymentAgainstSchema(document.RootElement, schemaPath).IsValid
            .Should().BeTrue("pattern is data inside const, not a JSON Schema keyword");
    }

    [Fact]
    public void A_property_named_default_is_checked_against_its_pattern()
    {
        const string schema = """{"type":"object","properties":{"default":{"type":"string","pattern":"^a$"}}}""";
        const string manifest = """{"default":"a\n"}""";
        var schemaPath = WriteTemp(schema);
        using var document = JsonDocument.Parse(manifest);

        DeployCommand.ValidateDeploymentAgainstSchema(document.RootElement, schemaPath).IsValid
            .Should().BeFalse("default is a property name here, so its schema pattern must reject a trailing newline");
    }

    [Fact]
    public void A_manifest_with_an_unknown_workload_key_fails_the_schema()
    {
        const string invalid = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
          "totallyUnknownKey": true } ] }
        """;

        using var doc = JsonDocument.Parse(invalid);
        DeployCommand.ValidateDeploymentAgainstSchema(doc.RootElement).IsValid
            .Should().BeFalse("additionalProperties:false must reject an unknown workload key");
    }

    [Fact]
    public async Task Deploy_validate_returns_0_for_a_valid_manifest()
    {
        var path = Path.Combine(FixtureDir, "deployment-bluetooth.json");
        var exit = await DeployCommand.RunAsync(new[] { "validate", path }, NullLog);
        exit.Should().Be(0);
    }

    [Fact]
    public async Task Deploy_validate_returns_1_for_a_schema_violating_manifest()
    {
        var bad = WriteTemp("""
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "latest" },
          "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
          "totallyUnknownKey": true } ] }
        """);
        var exit = await DeployCommand.RunAsync(new[] { "validate", bad }, NullLog);
        exit.Should().Be(1, "a manifest violating the schema/parser must fail with exit 1");
    }

    [Fact]
    public async Task Deploy_validate_returns_1_for_a_parser_only_violation_the_schema_cannot_express()
    {
        var bad = WriteTemp("""
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service",
          "volumes": [ { "id": "data", "mountPath": "/a", "size": "64Mi", "criticality": "cache" },
                       { "id": "data", "mountPath": "/b", "size": "64Mi", "criticality": "cache" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """);
        var exit = await DeployCommand.RunAsync(new[] { "validate", bad }, NullLog);
        exit.Should().Be(1, "a duplicate volume id (parser-only) must still fail validate");
    }

    [Fact]
    public async Task Deploy_validate_accepts_a_full_reeve_plugin_json_with_a_nested_deployment()
    {
        var bareBluetooth = File.ReadAllText(Path.Combine(FixtureDir, "deployment-bluetooth.json"));
        var wrapped = $$"""{ "pluginTypeId": "example.bluetooth", "deployment": {{bareBluetooth}} }""";
        var path = WriteTemp(wrapped);

        var exit = await DeployCommand.RunAsync(new[] { "validate", path }, NullLog);
        exit.Should().Be(0, "a full plugin manifest's nested deployment section must validate identically");
    }

    [Fact]
    public async Task Deploy_validate_returns_2_when_no_manifest_is_supplied()
    {
        var exit = await DeployCommand.RunAsync(new[] { "validate" }, NullLog);
        exit.Should().Be(2, "a missing manifest argument is a usage error");
    }

    [Fact]
    public async Task Deploy_validate_honors_an_explicit_schema_override_path()
    {
        var path = Path.Combine(FixtureDir, "deployment-zwave.json");
        var exit = await DeployCommand.RunAsync(new[] { "validate", path, "--schema", SchemaPath }, NullLog);
        exit.Should().Be(0, "the --schema override (the published file) must reach the same verdict as the embedded copy");
    }

    private static string WriteTemp(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"reeve-deploy-test-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        return path;
    }
}
