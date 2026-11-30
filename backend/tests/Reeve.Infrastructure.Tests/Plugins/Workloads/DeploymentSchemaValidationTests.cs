using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.PluginDev;
using CorvusSchema = Corvus.Text.Json.Validator.JsonSchema;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class DeploymentSchemaValidationTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    private static readonly string BaseDir = Path.Combine(AppContext.BaseDirectory, "Plugins", "Workloads");
    private static readonly string SchemaPath = Path.Combine(BaseDir, "deployment.schema.json");
    private static readonly string FixtureDir = Path.Combine(BaseDir, "fixtures");

    private static readonly Lazy<CorvusSchema> Schema = new(() => SchemaEvaluator.BuildFromFile(SchemaPath));

    [Fact]
    public void Schema_file_is_valid_json()
    {
        File.Exists(SchemaPath).Should().BeTrue($"the schema must be copied to the test output at {SchemaPath}");
        var act = () => JsonDocument.Parse(File.ReadAllText(SchemaPath));
        act.Should().NotThrow("deployment.schema.json must be well-formed JSON");
    }

    [Theory]
    [InlineData("deployment-matter.json")]
    [InlineData("deployment-bluetooth.json")]
    [InlineData("deployment-zwave.json")]
    [InlineData("deployment-http-health-example.json")]
    public void Example_manifests_validate_against_the_schema(string fixture)
    {
        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureDir, fixture)));

        var result = schema.Evaluate(instance.RootElement);

        var failures = result.Failures
            .Select(f => $"{f.InstanceLocation}: {f.Keyword}={f.Message}")
            .ToArray();

        result.IsValid.Should().BeTrue(
            $"the example '{fixture}' must satisfy deployment.schema.json. Failures: {string.Join(" | ", failures)}");
    }

    [Fact]
    public void Schema_rejects_a_manifest_with_an_unknown_top_level_workload_key()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
              "totallyUnknownKey": true
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("additionalProperties:false must reject an unknown workload key");
    }

    [Theory]
    [InlineData("\"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" },", "deployment.workloads[0].protocol")]
    [InlineData("\"apiSchema\": \"2\",", "deployment.workloads[0].apiSchema")]
    public void Schema_rejects_an_evicted_workload_field_the_parser_also_rejects(string evictedJson, string path)
    {
        AssertBothReject(
            HostModeManifest(workloadJson: evictedJson),
            DeploymentValidationCodes.EvictedManifestField,
            path);
    }

    [Theory]
    [InlineData("\"adapterType\": \"matter\"", DeploymentValidationCodes.EvictedManifestField, "deployment.workloads[0].health.adapterType")]
    [InlineData("\"bogusKey\": 1", DeploymentValidationCodes.UnknownKey, "deployment.workloads[0].health.bogusKey")]
    public void Schema_rejects_a_health_key_the_parser_also_rejects_under_a_HOST_mode(string healthKeyJson, string code, string path)
    {
        AssertBothReject(
            HostModeManifest(healthJson: "\"health\": { \"mode\": \"adapter-session\", " + healthKeyJson + " },"),
            code,
            path);
    }

    [Fact]
    public void Schema_rejects_a_whitespace_only_health_mode()
    {
        AssertBothReject(
            HostModeManifest(healthJson: "\"health\": { \"mode\": \"   \" },"),
            DeploymentValidationCodes.MissingField,
            "deployment.workloads[0].health.mode");
    }

    [Fact]
    public void The_manifest_those_cases_mutate_is_itself_accepted_by_both()
    {
        using var instance = JsonDocument.Parse(HostModeManifest());
        Schema.Value.Evaluate(instance.RootElement).IsValid.Should().BeTrue();

        DeploymentManifestParser.Parse(instance.RootElement, NoValidators, out var errors);
        errors.Should().BeEmpty();
    }

    private static string HostModeManifest(
        string workloadJson = "",
        string healthJson = "\"health\": { \"mode\": \"adapter-session\" },")
        => $$"""
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              {{workloadJson}}
              {{healthJson}}
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

    private static void AssertBothReject(string manifestJson, string expectedCode, string expectedPath)
    {
        using var instance = JsonDocument.Parse(manifestJson);
        Schema.Value.Evaluate(instance.RootElement).IsValid.Should().BeFalse(
            "the published schema is what a plugin repo's release CI runs");

        DeploymentManifestParser.Parse(instance.RootElement, NoValidators, out var parserErrors);
        parserErrors.Should().ContainSingle(e => e.Code == expectedCode && e.Path == expectedPath,
            "the parser is what the backend runs at install. Got: {0}",
            string.Join(" | ", parserErrors.Select(e => $"{e.Code}@{e.Path}")));
    }

    [Fact]
    public void Schema_accepts_a_workload_level_description()
    {
        const string valid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "description": "Restreams RTSP cameras so the browser can play them.",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(valid);
        var result = schema.Evaluate(instance.RootElement);

        var failures = result.Failures
            .Select(f => $"{f.InstanceLocation}: {f.Keyword}={f.Message}")
            .ToArray();

        result.IsValid.Should().BeTrue(
            $"a workload-level author description is a declared, optional key. Failures: {string.Join(" | ", failures)}");
    }

    [Fact]
    public void Schema_rejects_a_bad_image_digest()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "latest" },
              "kind": "service",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("the digest must match ^sha256:[0-9a-f]{64}$");
    }

    [Fact]
    public void Schema_rejects_per_node_with_volumes()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "per-node",
              "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ],
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("kind per-node forbids volumes[] (if/then with maxItems:0)");
    }

    [Fact]
    public void Schema_accepts_scan_per_node_without_volumes()
    {
        const string valid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "scan",
              "displayName": "Scan",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "scan-per-node",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(valid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeTrue("scan-per-node is a valid kind and forbids volumes only when present");
    }

    [Fact]
    public void Schema_rejects_scan_per_node_with_volumes()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "scan",
              "displayName": "Scan",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "scan-per-node",
              "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ],
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("kind scan-per-node forbids volumes[] (widened if/then with maxItems:0)");
    }

    [Fact]
    public void Schema_rejects_an_unknown_capability()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              "privileges": { "capabilities": ["SYS_TIME"] },
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("the capability enum is closed");
    }

    [Theory]
    [InlineData("port_bad_protocol", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "network": { "ports": [ { "name": "api", "port": 80, "protocol": "sctp" } ] },
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("port_bad_name", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "network": { "ports": [ { "name": "API_v1", "port": 80, "protocol": "tcp" } ] },
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("port_name_too_long", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "network": { "ports": [ { "name": "sixteencharsxxxx", "port": 80, "protocol": "tcp" } ] },
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("jsonpatch_extra_key", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
      "unsupportedPodPatch": [ { "op": "add", "path": "/spec/hostPID", "value": true, "sneaky": 1 } ] } ] }
    """)]
    [InlineData("jsonpatch_move_without_from", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
      "unsupportedPodPatch": [ { "op": "move", "path": "/spec/a" } ] } ] }
    """)]
    [InlineData("volume_relative_mount_path", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "volumes": [ { "id": "data", "mountPath": "data", "size": "64Mi", "criticality": "cache" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("volume_bad_id_slug", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "volumes": [ { "id": "Data_1", "mountPath": "/data", "size": "64Mi", "criticality": "cache" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("metrics_path_no_leading_slash", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "observability": { "metrics": { "port": 9090, "path": "metrics" } },
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("image_ref_with_tag", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "registry.example.com/reeve/x:2.6.0", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("env_from_bad_prefix", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "env": [ { "name": "X", "from": "secret:token" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("host_requirement_dbus_without_name", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "hostRequirements": [ { "kind": "dbus-service", "description": "BlueZ" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("empty_workloads", """{ "schemaVersion": 1, "workloads": [] }""")]
    [InlineData("configmap_mount_relative_path", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "configMapMount": [ { "mountPath": "etc/paa", "parameter": "p" } ],
      "parameters": [ { "name": "p", "type": "text" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("image_ref_with_embedded_digest", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "reg/x@sha256:1111111111111111111111111111111111111111111111111111111111111111",
                 "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("param_default_object", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "p", "type": "text", "default": { "a": 1 } } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("param_default_array", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "p", "type": "text", "default": [1, 2] } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("param_default_float", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "n", "type": "integer", "default": 1.5 } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("param_default_int_for_text", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "t", "type": "text", "default": 5 } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("param_default_int_for_storage_size", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "s", "type": "storageSize", "default": 512 } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("volume_size_space_quantity", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "volumes": [ { "id": "data", "mountPath": "/data", "size": "64 MB", "criticality": "cache" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("resources_cpu_abc", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "resources": { "requests": { "cpu": "abc" } },
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("bad_platform_token", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000",
                 "platforms": ["notaplatform"] },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("whitespace_display_name", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "   ",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("whitespace_host_requirement_name", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "hostRequirements": [ { "kind": "dbus-service", "name": "   " } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("jsonpatch_stray_bad_from", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
      "unsupportedPodPatch": [ { "op": "add", "path": "/spec/hostPID", "value": true, "from": "not-a-pointer" } ] } ] }
    """)]
    [InlineData("device_max_count_zero", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "maxCount": 0 } ] },
      "parameters": [ { "name": "acc", "type": "devicePath" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("device_max_count_nine", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "maxCount": 9 } ] },
      "parameters": [ { "name": "acc", "type": "devicePath" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("device_kind_bad", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "deviceKind": "gpu_render" } ] },
      "parameters": [ { "name": "acc", "type": "devicePath" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("device_group_bad", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "group": "render" } ] },
      "parameters": [ { "name": "acc", "type": "devicePath" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("parameter_name_with_brackets", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "acc[0]", "type": "text" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("parameter_name_with_colon", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "acc:gid", "type": "text" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("health_http_mode_null_probe", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "http", "http": null },
      "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("host_requirement_dbus_null_name", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "hostRequirements": [ { "kind": "dbus-service", "name": null } ],
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("jsonpatch_move_null_from", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
      "unsupportedPodPatch": [ { "op": "move", "path": "/spec/hostPID", "from": null } ] } ] }
    """)]
    [InlineData("image_null_ref_in_the_marketplace_form", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": null, "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("image_null_component_without_ref_or_digest", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "component": null },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("switch_key_on_a_text_parameter", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "text", "widget": "radio" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("switch_unknown_widget", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "enum", "enumValues": ["x"], "widget": "checkbox" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("switch_label_not_a_string", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "enum", "enumValues": ["x"], "enumLabels": { "x": 1 } } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("switch_label_blank", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "enum", "enumValues": ["x"], "enumLabels": { "x": "  " } } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("switch_label_control_character", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "enum", "enumValues": ["x"], "enumLabels": { "x": "bad\u0001label" } } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("switch_reveals_blank_name", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "enum", "section": "S", "enumValues": ["x"], "reveals": { "x": ["  "] } } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("switch_reveals_not_a_list", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "enum", "enumValues": ["x"], "section": "S", "reveals": { "x": "T" } },
                                         { "name": "b", "type": "text", "section": "T" } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("image_component_with_a_real_ref", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "component": "discovery-host", "ref": "r" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("fs_group_zero", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "cache" } ],
      "privileges": { "fsGroup": 0 },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("fs_group_above_range", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "cache" } ],
      "privileges": { "fsGroup": 65535 },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("fs_group_not_an_integer", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "cache" } ],
      "privileges": { "fsGroup": "1654" },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    public void Schema_rejects_manifests_the_parser_also_rejects(string label, string manifest)
    {
        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().NotBeEmpty($"the parser must reject '{label}' (that is the contract the schema mirrors)");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeFalse(
            $"the shipped schema must reject '{label}' in lockstep with the parser (CI catches it, not the operator's cluster)");
    }

    [Theory]
    [InlineData("tcp")]
    [InlineData("TCP")]
    [InlineData("Tcp")]
    [InlineData("uDp")]
    public void Schema_and_parser_agree_on_port_protocol_case(string protocol)
    {
        var manifest = $$"""
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service",
          "network": { "ports": [ { "name": "api", "port": 80, "protocol": "{{protocol}}" } ] },
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidPortProtocol,
                $"the parser accepts case-insensitive '{protocol}'");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue(
            $"the schema must accept '{protocol}' in lockstep with the parser's case-insensitive match");
    }

    [Fact]
    public void Schema_and_parser_agree_null_default_is_accepted()
    {
        const string manifest = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "parameters": [ { "name": "n", "type": "integer", "default": null } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty("null default = no default; the parser reports nothing");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue("the schema default union includes null so both layers agree");
    }

    [Theory]
    [InlineData("1654.0")]
    [InlineData("1.654e3")]
    public void Schema_alone_accepts_integral_decimal_tokens_while_parser_rejects_them(string value)
    {
        var manifest = HostModeManifest(workloadJson:
            $"\"parameters\": [ {{ \"name\": \"n\", \"type\": \"integer\", \"default\": {value} }} ],");
        using var instance = JsonDocument.Parse(manifest);

        Schema.Value.Evaluate(instance.RootElement).IsValid.Should().BeTrue(
            "The published schema admits mathematical integers; the plugin gate applies the parser token rule");
        DeploymentManifestParser.Parse(instance.RootElement, NoValidators, out var errors);
        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.InvalidParameterDefault
            && e.Path == "deployment.workloads[0].parameters[0].default",
            "the pinned parser requires an integer JSON token for integer fields");
    }

    [Fact]
    public void Schema_rejects_an_unknown_rfc6902_op()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
              "unsupportedPodPatch": [ { "op": "frobnicate", "path": "/spec/hostPID", "value": true } ]
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("the RFC 6902 op enum is closed");
    }

    [Fact]
    public void Schema_accepts_a_manifest_declaring_network_attachments()
    {
        const string valid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              "network": { "attachments": [ { "parameter": "lanAttachment", "description": "camera VLAN" } ] },
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
              "parameters": [ { "name": "lanAttachment", "type": "networkAttachment" } ]
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(valid);
        var result = schema.Evaluate(instance.RootElement);

        var failures = result.Failures
            .Select(f => $"{f.InstanceLocation}: {f.Keyword}={f.Message}")
            .ToArray();

        result.IsValid.Should().BeTrue(
            $"network.attachments[] is a valid optional slot. Failures: {string.Join(" | ", failures)}");
    }

    [Fact]
    public void Schema_rejects_an_unknown_key_inside_a_network_attachment_slot()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              "network": { "attachments": [ { "parameter": "lanAttachment", "descriptionn": "typo" } ] },
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
              "parameters": [ { "name": "lanAttachment", "type": "networkAttachment" } ]
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("additionalProperties:false must reject an unknown key inside a slot");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Schema_and_parser_agree_device_max_count_bounds_are_accepted(int maxCount)
    {
        var manifest = $$"""
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "maxCount": {{maxCount}} } ] },
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty($"the parser accepts maxCount {maxCount} (in range 1-8)");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue($"the schema must accept maxCount {maxCount} in lockstep with the parser");
    }

    [Theory]
    [InlineData("usb-serial")]
    [InlineData("gpu-render")]
    [InlineData("accelerator")]
    public void Schema_and_parser_agree_each_legal_device_kind_is_accepted(string deviceKind)
    {
        var manifest = $$"""
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "deviceKind": "{{deviceKind}}" } ] },
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty($"the parser accepts deviceKind '{deviceKind}'");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue($"the schema must accept deviceKind '{deviceKind}' in lockstep with the parser");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1654)]
    [InlineData(65534)]
    public void Schema_and_parser_agree_a_privileges_fs_group_in_range_is_accepted(int fsGroup)
    {
        var manifest = $$"""
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "cache" } ],
          "privileges": { "fsGroup": {{fsGroup}} },
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty($"the parser accepts fsGroup {fsGroup} (in range 1-65534)");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue($"the schema must accept fsGroup {fsGroup} in lockstep with the parser");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("auto")]
    public void Schema_and_parser_agree_each_legal_device_group_is_accepted(string group)
    {
        var manifest = $$"""
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "group": "{{group}}" } ] },
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty($"the parser accepts group '{group}'");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue($"the schema must accept group '{group}' in lockstep with the parser");
    }

    [Fact]
    public void Schema_and_parser_agree_a_parameter_switch_is_accepted()
    {
        const string manifest = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service",
          "parameters": [
            { "name": "source", "type": "enum", "section": "Radio", "enumValues": ["none", "proxy", "esp"],
              "default": "none", "widget": "radio",
              "enumLabels": { "none": "None", "proxy": "Proxy" },
              "reveals": { "proxy": ["Radio: proxy"], "esp": ["Radio: ESP32"] } },
            { "name": "proxyUrl", "type": "text", "section": "Radio: proxy" },
            { "name": "espHost", "type": "text", "section": "Radio: ESP32" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty("the parser accepts a valid switch. Errors: "
                + string.Join(" | ", parserErrors.Select(e => $"{e.Path}: {e.Code}")));
        }

        using var instance = JsonDocument.Parse(manifest);
        Schema.Value.Evaluate(instance.RootElement).IsValid.Should().BeTrue(
            "the schema must accept a valid switch in lockstep with the parser");
    }

    [Fact]
    public void Schema_and_parser_agree_a_dotted_parameter_name_is_accepted()
    {
        const string manifest = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "parameters": [ { "name": "resources.requests.cpu.note", "type": "text" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty("the parser accepts a dotted parameter name");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue("the schema must accept a dotted parameter name in lockstep with the parser");
    }

    [Fact]
    public void Schema_and_parser_agree_a_null_device_max_count_is_accepted()
    {
        const string manifest = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "maxCount": null } ] },
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty("the parser treats a null maxCount as 'not supplied' (stays at the default 1)");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue("the schema must accept a null maxCount in lockstep with the parser");
    }

    [Fact]
    public void Schema_and_parser_agree_a_null_device_kind_is_accepted()
    {
        const string manifest = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "deviceKind": null } ] },
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty("the parser treats a null deviceKind as 'not supplied' (no filter)");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue("the schema must accept a null deviceKind in lockstep with the parser");
    }

    [Fact]
    public void Schema_and_parser_agree_a_null_device_group_is_accepted()
    {
        const string manifest = """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service", "privileges": { "devices": [ { "parameter": "acc", "group": null } ] },
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """;

        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty("the parser treats a null group as 'not supplied' (defaults to none)");
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);
        result.IsValid.Should().BeTrue("the schema must accept a null group in lockstep with the parser");
    }

    [Fact]
    public void Schema_rejects_a_network_attachment_slot_without_a_parameter()
    {
        const string invalid = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "w",
              "displayName": "W",
              "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
              "kind": "service",
              "network": { "attachments": [ { "description": "no binding" } ] },
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """;

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(invalid);
        var result = schema.Evaluate(instance.RootElement);

        result.IsValid.Should().BeFalse("`parameter` is required on a network attachment slot");
    }

    [Theory]
    [InlineData("workload_description", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W", "description": null,
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("reeve_api_schema", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" },
      "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": null } } } ] }
    """)]
    [InlineData("workload_resources", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W", "resources": null,
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("resources_requests_and_limits", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "resources": { "requests": null, "limits": null },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("resource_quantities_cpu_and_memory", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "resources": { "requests": { "cpu": null, "memory": null } },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("workload_network", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W", "network": null,
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("network_booleans", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "network": { "hostNetwork": null, "mdns": null, "ipv6Required": null },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("network_attachment_slot_description", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "network": { "attachments": [ { "parameter": "na", "description": null } ] },
      "parameters": [ { "name": "na", "type": "networkAttachment" } ],
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("workload_privileges", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W", "privileges": null,
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("privilege_booleans", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "privileges": { "privileged": null, "runAsRoot": null, "hostDbus": null, "tunDevice": null, "callsBackendRest": null },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("privileges_node_local_state", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "privileges": { "nodeLocalState": null },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("node_local_state_description", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "privileges": { "nodeLocalState": { "subdir": "state", "criticality": "cache", "description": null } },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("host_path_description", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "privileges": { "hostPaths": [ { "parameter": "hp", "mountPath": "/host/sys", "description": null } ] },
      "parameters": [ { "name": "hp", "type": "hostPath" } ],
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("volume_description_and_access_mode", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "cache", "description": null, "accessMode": null } ],
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("health_container_mode_sub_fields", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container", "heartbeatSeconds": null, "http": null },
      "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("health_http_mode_adapter_fields", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "health": { "mode": "http", "http": { "port": 8080 }, "heartbeatSeconds": null },
      "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("health_adapter_session_optional_fields", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "health": { "mode": "adapter-session", "heartbeatSeconds": null, "http": null },
      "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("http_probe_paths", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service",
      "health": { "mode": "http", "http": { "port": 8080, "livenessPath": null, "readinessPath": null } },
      "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("host_requirement_name_and_description", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "hostRequirements": [ { "kind": "multicast", "name": null, "description": null } ],
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("workload_observability", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W", "observability": null,
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("observability_metrics", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "observability": { "metrics": null },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("parameter_optional_fields", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "parameters": [ { "name": "p", "type": "text", "displayName": null, "description": null, "required": null, "hint": null, "section": null } ],
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("image_tag", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000", "tag": null },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("image_null_component_keeps_the_marketplace_form", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000", "component": null },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("image_null_ref_digest_tag_in_the_product_form", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "component": "discovery-host", "ref": null, "digest": null, "tag": null },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("parameter_switch_keys", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "enum", "enumValues": ["x"], "widget": null, "enumLabels": null, "reveals": null } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("parameter_switch_keys_null_on_text", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "parameters": [ { "name": "a", "type": "text", "widget": null, "enumLabels": null, "reveals": null } ],
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("workload_unsupported_pod_patch", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W", "unsupportedPodPatch": null,
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    [InlineData("json_patch_from_on_a_non_move_op", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
      "unsupportedPodPatch": [ { "op": "add", "path": "/spec/hostPID", "value": true, "from": null } ] } ] }
    """)]
    [InlineData("privilege_fs_group", """
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "cache" } ],
      "privileges": { "fsGroup": null },
      "image": { "ref": "r", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
      "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """)]
    public void Schema_and_parser_agree_an_explicit_null_optional_field_is_accepted(string label, string manifest)
    {
        using (var doc = JsonDocument.Parse(manifest))
        {
            DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var parserErrors);
            parserErrors.Should().BeEmpty(
                $"the parser reads a null '{label}' as 'not supplied' and reports nothing. Errors: "
                + string.Join(" | ", parserErrors.Select(e => $"{e.Path}: {e.Code}")));
        }

        var schema = Schema.Value;
        using var instance = JsonDocument.Parse(manifest);
        var result = schema.Evaluate(instance.RootElement);

        var failures = result.Failures
            .Select(f => $"{f.InstanceLocation}: {f.Keyword}={f.Message}")
            .ToArray();

        result.IsValid.Should().BeTrue(
            $"the schema must accept a null '{label}' in lockstep with the parser. Failures: {string.Join(" | ", failures)}");
    }
}
