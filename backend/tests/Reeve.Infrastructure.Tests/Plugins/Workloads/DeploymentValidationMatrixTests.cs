using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class DeploymentValidationMatrixTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    private const string GoodDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";

    private static string ValidWorkload(string body = "", string reeveExtra = "") => $$"""
        {
          "id": "adapter",
          "displayName": "Adapter",
          "image": { "ref": "registry.example.com/reeve/adapter", "digest": "{{GoodDigest}}" },
          "kind": "service",
          "health": { "mode": "container" },
          "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" }{{reeveExtra}} } }
          {{(string.IsNullOrEmpty(body) ? "" : "," + body)}}
        }
        """;

    private static string Wrap(params string[] workloads) =>
        $$"""{ "schemaVersion": 1, "workloads": [ {{string.Join(",", workloads)}} ] }""";

    private static IReadOnlyList<DeploymentValidationError> ValidateJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);
        return errors;
    }

    private static IReadOnlyList<DeploymentValidationError> Validate(params string[] workloads) =>
        ValidateJson(Wrap(workloads));

    private static IReadOnlyList<DeploymentValidationError> ValidateWithReeve(params string[] workloads)
    {
        using var doc = JsonDocument.Parse(Wrap(workloads));
        DeploymentManifestParser.Parse(doc.RootElement, ReeveManifestExtensionValidator.Registered, out var errors);
        return errors;
    }

    [Fact]
    public void Minimal_valid_workload_has_zero_errors() =>
        Validate(ValidWorkload()).Should().BeEmpty();

    [Fact]
    public void Rule01_wrong_schema_version_errors_not_throws()
    {
        var errors = ValidateJson("""{ "schemaVersion": 2, "workloads": [] }""");
        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.UnsupportedSchemaVersion);
    }

    [Theory]
    [InlineData("Adapter")]
    [InlineData("has_underscore")]
    [InlineData("has space")]
    [InlineData("waaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaay-too-long")]
    public void Rule02_invalid_workload_id_errors(string badId)
    {
        var wl = ValidWorkload().Replace("\"id\": \"adapter\"", $"\"id\": \"{badId}\"");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidWorkloadId && e.Path == "deployment.workloads[0].id");
    }

    [Fact]
    public void Rule02_duplicate_workload_id_errors()
    {
        var errors = Validate(ValidWorkload(), ValidWorkload());
        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.DuplicateWorkloadId);
    }

    [Fact]
    public void Rule03_image_ref_with_tag_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"ref\": \"registry.example.com/reeve/adapter\"",
            "\"ref\": \"registry.example.com/reeve/adapter:2.6.0\"");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.ImageRefHasTag && e.Path == "deployment.workloads[0].image.ref");
    }

    [Fact]
    public void Rule03_registry_port_in_ref_is_not_a_tag()
    {
        var wl = ValidWorkload().Replace(
            "\"ref\": \"registry.example.com/reeve/adapter\"",
            "\"ref\": \"registry.example.com:5000/reeve/adapter\"");
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.ImageRefHasTag);
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("sha256:short")]
    [InlineData("sha256:GGGG111111111111111111111111111111111111111111111111111111111111")]
    [InlineData("md5:1111111111111111111111111111111111111111111111111111111111111111")]
    public void Rule04_bad_image_digest_errors(string badDigest)
    {
        var wl = ValidWorkload().Replace(GoodDigest, badDigest);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidImageDigest && e.Path == "deployment.workloads[0].image.digest");
    }

    [Fact]
    public void Rule05_bad_platform_token_errors()
    {
        var wl = ValidWorkload("\"image\": { \"ref\": \"r/x\", \"digest\": \"" + GoodDigest + "\", \"platforms\": [\"linux/amd64\", \"amd64\"] }")
            .Replace($"\"image\": {{ \"ref\": \"registry.example.com/reeve/adapter\", \"digest\": \"{GoodDigest}\" }},", "");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidPlatformToken &&
            e.Path == "deployment.workloads[0].image.platforms[1]");
    }

    private static string ComponentWorkload(string imageBody) => $$"""
        {
          "id": "vd",
          "displayName": "Virtual Devices",
          "image": {{imageBody}},
          "kind": "service",
          "health": { "mode": "container" },
          "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
        }
        """;

    [Fact]
    public void image_component_parses_with_no_ref_or_digest_required()
    {
        var errors = Validate(ComponentWorkload("""{ "component": "virtual-devices" }"""));
        errors.Should().BeEmpty();
    }

    [Fact]
    public void image_component_still_allows_platforms()
    {
        var errors = Validate(ComponentWorkload("""{ "component": "discovery-host", "platforms": ["linux/amd64"] }"""));
        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(""" { "component": "vd", "ref": "registry.example.com/reeve/vd" } """)]
    [InlineData(""" { "component": "vd", "digest": "sha256:1111111111111111111111111111111111111111111111111111111111111111" } """)]
    [InlineData(""" { "component": "vd", "tag": "1.2.3" } """)]
    public void image_component_combined_with_ref_digest_or_tag_is_a_conflict(string imageBody)
    {
        var errors = Validate(ComponentWorkload(imageBody));
        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.ImageComponentConflict);
    }

    [Theory]
    [InlineData("Virtual-Devices")]
    [InlineData("has_underscore")]
    [InlineData("waaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaay-too-long")]
    public void bad_component_slug_errors(string badSlug)
    {
        var errors = Validate(ComponentWorkload($$"""{ "component": "{{badSlug}}" }"""));
        errors.Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidImageComponent && e.Path == "deployment.workloads[0].image.component");
    }

    [Fact]
    public void empty_component_slug_errors()
    {
        var errors = Validate(ComponentWorkload("""{ "component": "" }"""));
        errors.Should().Contain(e => e.Path == "deployment.workloads[0].image.component");
    }

    [Fact]
    public void external_ref_plus_digest_form_is_accepted()
    {
        Validate(ValidWorkload()).Should().BeEmpty();
    }

    [Fact]
    public void Rule06_per_node_with_volumes_errors()
    {
        var wl = ValidWorkload("""
            "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ]
            """).Replace("\"kind\": \"service\"", "\"kind\": \"per-node\"");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.PerNodeVolumesForbidden &&
            e.Path == "deployment.workloads[0].volumes");
    }

    [Fact]
    public void Rule06_per_node_without_volumes_is_fine()
    {
        var wl = ValidWorkload().Replace("\"kind\": \"service\"", "\"kind\": \"per-node\"");
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.PerNodeVolumesForbidden);
    }

    [Fact]
    public void Rule07_volume_relative_mount_path_errors()
    {
        var wl = ValidWorkload("""
            "volumes": [ { "id": "data", "mountPath": "data", "size": "64Mi", "criticality": "cache" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidMountPath &&
            e.Path == "deployment.workloads[0].volumes[0].mountPath");
    }

    [Fact]
    public void Rule07_volume_bad_size_quantity_errors()
    {
        var wl = ValidWorkload("""
            "volumes": [ { "id": "data", "mountPath": "/data", "size": "64 Mi", "criticality": "cache" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidQuantity &&
            e.Path == "deployment.workloads[0].volumes[0].size");
    }

    [Fact]
    public void Rule07_volume_non_rwo_access_mode_errors()
    {
        var wl = ValidWorkload("""
            "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "cache", "accessMode": "rwx" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidAccessMode &&
            e.Path == "deployment.workloads[0].volumes[0].accessMode");
    }

    [Fact]
    public void Rule07_duplicate_volume_id_errors()
    {
        var wl = ValidWorkload("""
            "volumes": [
              { "id": "data", "mountPath": "/a", "size": "64Mi", "criticality": "cache" },
              { "id": "data", "mountPath": "/b", "size": "64Mi", "criticality": "cache" }
            ]
            """);
        Validate(wl).Should().Contain(e => e.Code == DeploymentValidationCodes.DuplicateVolumeId);
    }

    [Fact]
    public void Rule07_bad_volume_id_slug_errors()
    {
        var wl = ValidWorkload("""
            "volumes": [ { "id": "Data_1", "mountPath": "/a", "size": "64Mi", "criticality": "cache" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidVolumeId &&
            e.Path == "deployment.workloads[0].volumes[0].id");
    }

    [Fact]
    public void Rule08_duplicate_capability_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "capabilities": ["NET_ADMIN", "NET_ADMIN"] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DuplicateCapability &&
            e.Path == "deployment.workloads[0].privileges.capabilities");
    }

    [Fact]
    public void Rule09_device_param_default_outside_dev_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [ { "parameter": "serialPort" } ] },
            "parameters": [ { "name": "serialPort", "type": "devicePath", "default": "/etc/evil" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DisallowedPathPrefix &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void Rule09_device_param_default_under_dev_is_fine()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [ { "parameter": "serialPort" } ] },
            "parameters": [ { "name": "serialPort", "type": "devicePath", "default": "/dev/ttyUSB0" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.DisallowedPathPrefix);
    }

    [Fact]
    public void Device_slot_defaults_to_one_device_no_kind_and_no_group()
    {
        var json = Wrap(ValidWorkload("""
          "parameters": [ { "name": "stick", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "stick" } ] }
          """));

        using var doc = JsonDocument.Parse(json);
        var manifest = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);

        errors.Should().BeEmpty();
        var device = manifest!.Workloads[0].Privileges!.Devices[0];
        device.MaxCount.Should().Be(1);
        device.DeviceKind.Should().BeNull();
        device.Group.Should().Be(WorkloadDeviceGroup.None);
    }

    [Fact]
    public void Device_slot_reads_maxCount_deviceKind_and_group()
    {
        var json = Wrap(ValidWorkload("""
          "parameters": [ { "name": "accelerator", "type": "devicePath" } ],
          "privileges": { "devices": [
            { "parameter": "accelerator", "maxCount": 4, "deviceKind": "gpu-render", "group": "auto" } ] }
          """));

        using var doc = JsonDocument.Parse(json);
        var manifest = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);

        errors.Should().BeEmpty();
        var device = manifest!.Workloads[0].Privileges!.Devices[0];
        device.MaxCount.Should().Be(4);
        device.DeviceKind.Should().Be(WorkloadDeviceKind.GpuRender);
        device.Group.Should().Be(WorkloadDeviceGroup.Auto);
    }

    [Fact]
    public void Device_slot_null_maxCount_defaults_to_one_like_an_absent_field()
    {
        var json = Wrap(ValidWorkload("""
          "parameters": [ { "name": "stick", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "stick", "maxCount": null } ] }
          """));

        using var doc = JsonDocument.Parse(json);
        var manifest = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);

        errors.Should().BeEmpty();
        manifest!.Workloads[0].Privileges!.Devices[0].MaxCount.Should().Be(1);
    }

    [Fact]
    public void Device_slot_non_numeric_maxCount_still_errors_as_wrong_type()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "stick", "type": "devicePath" } ],
            "privileges": { "devices": [ { "parameter": "stick", "maxCount": "four" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].privileges.devices[0].maxCount");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(-1)]
    public void Device_maxCount_outside_one_to_eight_is_rejected(int maxCount)
    {
        var errors = Validate(ValidWorkload($$"""
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "acc", "maxCount": {{maxCount}} } ] }
          """));

        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.InvalidDeviceMaxCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Device_maxCount_at_the_range_boundaries_is_accepted(int maxCount)
    {
        var errors = Validate(ValidWorkload($$"""
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "acc", "maxCount": {{maxCount}} } ] }
          """));

        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidDeviceMaxCount);
    }

    [Fact]
    public void A_non_numeric_maxCount_reports_the_type_error_only_not_a_range_error()
    {
        var errors = Validate(ValidWorkload("""
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "acc", "maxCount": "four" } ] }
          """));

        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.WrongType);
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidDeviceMaxCount);
    }

    [Fact]
    public void A_non_integer_numeric_maxCount_reports_the_type_error_only_not_a_range_error()
    {
        var errors = Validate(ValidWorkload("""
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "acc", "maxCount": 4.5 } ] }
          """));

        var maxCountErrors = errors.Where(e => e.Path == "deployment.workloads[0].privileges.devices[0].maxCount").ToList();
        maxCountErrors.Should().ContainSingle().Which.Code.Should().Be(DeploymentValidationCodes.WrongType);
    }

    [Fact]
    public void Unknown_deviceKind_is_rejected_not_silently_dropped()
    {
        var errors = Validate(ValidWorkload("""
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "acc", "deviceKind": "gpu_render" } ] }
          """));

        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.InvalidDeviceKind);
    }

    [Fact]
    public void Unknown_device_group_is_rejected()
    {
        var errors = Validate(ValidWorkload("""
          "parameters": [ { "name": "acc", "type": "devicePath" } ],
          "privileges": { "devices": [ { "parameter": "acc", "group": "render" } ] }
          """));

        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.InvalidDeviceGroup);
    }

    [Fact]
    public void Rule10_dbus_host_path_default_widened_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostDbus": true },
            "parameters": [ { "name": "dbusHostPath", "type": "text", "default": "/etc" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DisallowedPathPrefix &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void Rule10_host_dbus_without_declared_path_is_fine()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostDbus": true }
            """);
        Validate(wl).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/absolute")]
    [InlineData("../escape")]
    [InlineData("a/../../etc")]
    public void Rule11_unsafe_node_local_subdir_errors(string subdir)
    {
        var wl = ValidWorkload($$"""
            "privileges": { "nodeLocalState": { "subdir": "{{subdir}}", "criticality": "critical" } }
            """).Replace("\"kind\": \"service\"", "\"kind\": \"per-node\"");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidNodeLocalSubdir &&
            e.Path == "deployment.workloads[0].privileges.nodeLocalState.subdir");
    }

    [Fact]
    public void Rule12_adapter_session_zero_heartbeat_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }",
            "\"health\": { \"mode\": \"adapter-session\", \"heartbeatSeconds\": 0 }");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidHeartbeat &&
            e.Path == "deployment.workloads[0].health.heartbeatSeconds");
    }

    [Fact]
    public void Rule12_negative_heartbeat_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }",
            "\"health\": { \"mode\": \"adapter-session\", \"heartbeatSeconds\": -5 }");
        Validate(wl).Should().Contain(e => e.Code == DeploymentValidationCodes.InvalidHeartbeat);
    }

    [Fact]
    public void Rule12_http_probe_port_out_of_range_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }",
            "\"health\": { \"mode\": \"http\", \"http\": { \"port\": 70000 } }");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidPort &&
            e.Path == "deployment.workloads[0].health.http.port");
    }

    [Fact]
    public void Rule14_duplicate_port_name_errors()
    {
        var wl = ValidWorkload("""
            "network": { "ports": [ { "name": "api", "port": 80, "protocol": "tcp" }, { "name": "api", "port": 81, "protocol": "tcp" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DuplicatePortName &&
            e.Path == "deployment.workloads[0].network.ports");
    }

    [Theory]
    [InlineData("API")]
    [InlineData("api_v1")]
    [InlineData("a:b")]
    [InlineData("api.v1")]
    [InlineData("-api")]
    [InlineData("api-")]
    [InlineData("api--v1")]
    [InlineData("1234")]
    [InlineData("sixteencharsxxxx")]
    public void Rule14_port_name_that_is_not_an_iana_svc_name_errors(string name)
    {
        var wl = ValidWorkload($$"""
            "network": { "ports": [ { "name": "{{name}}", "port": 80, "protocol": "tcp" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidPortName &&
            e.Path == "deployment.workloads[0].network.ports[0].name");
    }

    [Theory]
    [InlineData("api")]
    [InlineData("a")]
    [InlineData("web-ui")]
    [InlineData("h2c-9090")]
    [InlineData("fifteencharsxx")]
    [InlineData("fifteencharsxxx")]
    public void Rule14_iana_svc_name_port_names_are_accepted(string name)
    {
        var wl = ValidWorkload($$"""
            "network": { "ports": [ { "name": "{{name}}", "port": 80, "protocol": "tcp" } ] }
            """);
        Validate(wl).Should().BeEmpty();
    }

    [Fact]
    public void Rule14_port_name_rule_does_not_fire_when_the_name_is_absent()
    {
        var wl = ValidWorkload("""
            "network": { "ports": [ { "port": 80, "protocol": "tcp" } ] }
            """);
        var errors = Validate(wl);
        errors.Should().Contain(e =>
            e.Code == DeploymentValidationCodes.MissingField &&
            e.Path == "deployment.workloads[0].network.ports[0].name");
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidPortName);
    }

    [Fact]
    public void Rule14_port_out_of_range_errors()
    {
        var wl = ValidWorkload("""
            "network": { "ports": [ { "name": "api", "port": 99999, "protocol": "tcp" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidPort &&
            e.Path == "deployment.workloads[0].network.ports[0].port");
    }

    [Fact]
    public void Rule14_bad_port_protocol_errors()
    {
        var wl = ValidWorkload("""
            "network": { "ports": [ { "name": "api", "port": 80, "protocol": "sctp" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidPortProtocol &&
            e.Path == "deployment.workloads[0].network.ports[0].protocol");
    }

    [Fact]
    public void Rule14_uppercase_TCP_protocol_is_accepted()
    {
        var wl = ValidWorkload("""
            "network": { "ports": [ { "name": "matter", "port": 5540, "protocol": "TCP" } ] }
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidPortProtocol);
    }

    [Fact]
    public void Rule14_metrics_port_out_of_range_errors()
    {
        var wl = ValidWorkload("""
            "observability": { "metrics": { "port": 0, "path": "/metrics" } }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidPort &&
            e.Path == "deployment.workloads[0].observability.metrics.port");
    }

    [Theory]
    [InlineData("8080.5")]
    [InlineData("99999999999")]
    public void Rule14_non_int32_port_reports_only_wrong_type(string badPort)
    {
        var wl = ValidWorkload($$"""
            "network": { "ports": [ { "name": "api", "port": {{badPort}}, "protocol": "tcp" } ] }
            """);
        var errors = Validate(wl);
        errors.Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].network.ports[0].port");
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidPort);
    }

    [Theory]
    [InlineData("9090.5")]
    [InlineData("99999999999")]
    public void Rule14_non_int32_metrics_port_reports_only_wrong_type(string badPort)
    {
        var wl = ValidWorkload($$"""
            "observability": { "metrics": { "port": {{badPort}}, "path": "/metrics" } }
            """);
        var errors = Validate(wl);
        errors.Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].observability.metrics.port");
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidPort);
    }

    [Fact]
    public void Rule14_metrics_path_without_leading_slash_errors()
    {
        var wl = ValidWorkload("""
            "observability": { "metrics": { "port": 9090, "path": "metrics" } }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidMetricsPath &&
            e.Path == "deployment.workloads[0].observability.metrics.path");
    }

    [Fact]
    public void Rule15_env_references_undeclared_parameter_errors()
    {
        var wl = ValidWorkload("""
            "env": [ { "name": "X", "from": "parameter:doesNotExist" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UndeclaredParameterReference &&
            e.Path == "deployment.workloads[0].env[0].from");
    }

    [Fact]
    public void Rule15_device_references_undeclared_parameter_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [ { "parameter": "ghostPort" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UndeclaredParameterReference &&
            e.Path == "deployment.workloads[0].privileges.devices[0].parameter");
    }

    [Fact]
    public void Rule15_reference_to_declared_parameter_is_fine()
    {
        var wl = ValidWorkload("""
            "env": [ { "name": "X", "from": "parameter:token" } ],
            "parameters": [ { "name": "token", "type": "text" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.UndeclaredParameterReference);
    }

    [Fact]
    public void Rule16_reference_to_reserved_dbusHostPath_resolves_without_declaration()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostDbus": true },
            "env": [ { "name": "DBUS", "from": "parameter:dbusHostPath" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.UndeclaredParameterReference);
    }

    [Fact]
    public void Rule16_reference_to_reserved_hostPort_for_declared_port_resolves()
    {
        var wl = ValidWorkload("""
            "network": { "ports": [ { "name": "api", "port": 80, "protocol": "tcp" } ] },
            "env": [ { "name": "HP", "from": "parameter:port.api.hostPort" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.UndeclaredParameterReference);
    }

    [Fact]
    public void Rule16_reference_to_reserved_existingClaim_for_declared_volume_resolves()
    {
        var wl = ValidWorkload("""
            "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ],
            "env": [ { "name": "EC", "from": "parameter:existingClaim.data" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.UndeclaredParameterReference);
    }

    [Fact]
    public void Rule16_reference_to_reserved_resources_group_resolves()
    {
        var wl = ValidWorkload("""
            "env": [ { "name": "CPU", "from": "parameter:resources.requests.cpu" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.UndeclaredParameterReference);
    }

    [Fact]
    public void Rule16_declaring_reserved_name_with_changed_type_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostDbus": true },
            "parameters": [ { "name": "dbusHostPath", "type": "integer", "required": true } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.ReservedParameterOverride &&
            e.Path == "deployment.workloads[0].parameters[0]");
    }

    [Fact]
    public void Rule16_declaring_reserved_name_with_only_default_and_hint_is_fine()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostDbus": true },
            "parameters": [ { "name": "dbusHostPath", "type": "text", "default": "/run/dbus", "hint": "socket dir" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.ReservedParameterOverride);
    }

    [Fact]
    public void Rule17_duplicate_parameter_name_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "p", "type": "text" }, { "name": "p", "type": "integer" } ]
            """);
        Validate(wl).Should().Contain(e => e.Code == DeploymentValidationCodes.DuplicateParameterName);
    }

    [Fact]
    public void Rule17_enum_without_enum_values_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "mode", "type": "enum" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.MissingEnumValues &&
            e.Path == "deployment.workloads[0].parameters[0]");
    }

    [Fact]
    public void Rule17_integer_default_not_an_int_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "n", "type": "integer", "default": "not-a-number" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void Rule17_enum_default_outside_enum_values_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "mode", "type": "enum", "enumValues": ["auto", "manual"], "default": "turbo" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void Rule17_device_path_default_outside_dev_errors_even_without_device_ref()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "serialPort", "type": "devicePath", "default": "/etc/x" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DisallowedPathPrefix &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Theory]
    [InlineData("acc[0]")]
    [InlineData("acc]")]
    [InlineData("acc:gid")]
    public void Declared_parameter_name_cannot_contain_index_or_reserved_punctuation(string name)
    {
        var errors = Validate(ValidWorkload($$"""
            "parameters": [ { "name": "{{name}}", "type": "devicePath" } ]
            """));

        errors.Should().Contain(e => e.Code == DeploymentValidationCodes.InvalidParameterName);
    }

    [Fact]
    public void Ordinary_parameter_names_are_still_accepted()
    {
        Validate(ValidWorkload("""
            "parameters": [ { "name": "resources.requests.cpu.note", "type": "text" } ]
            """)).Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidParameterName);
    }

    [Fact]
    public void Rule18_env_from_without_known_prefix_errors()
    {
        var wl = ValidWorkload("""
            "env": [ { "name": "X", "from": "secret:token" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidEnvSource &&
            e.Path == "deployment.workloads[0].env[0].from");
    }

    [Theory]
    [InlineData("bootstrap:gatewayUrl")]
    [InlineData("bootstrap:workloadToken")]
    [InlineData("bootstrap:instanceId")]
    [InlineData("bootstrap:specHash")]
    [InlineData("bootstrap:backendBaseUrl")]
    public void Rule18_closed_bootstrap_keys_are_accepted(string from)
    {
        var wl = ValidWorkload($$"""
            "env": [ { "name": "X", "from": "{{from}}" } ]
            """);
        ValidateWithReeve(wl).Should().NotContain(e =>
            e.Code == DeploymentValidationCodes.UnknownBootstrapKey || e.Code == DeploymentValidationCodes.InvalidEnvSource);
    }

    [Theory]
    [InlineData("bootstrap:mqttUri")]
    [InlineData("bootstrap:mqttFoo")]
    [InlineData("bootstrap:totallyMadeUp")]
    public void Rule18_unknown_bootstrap_keys_error(string from)
    {
        var wl = ValidWorkload($$"""
            "env": [ { "name": "X", "from": "{{from}}" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownBootstrapKey &&
            e.Path == "deployment.workloads[0].env[0].from");
    }

    [Theory]
    [InlineData("bootstrap:mqttBrokerUrl")]
    [InlineData("bootstrap:mqttUsername")]
    [InlineData("bootstrap:mqttPassword")]
    public void Rule18_the_host_answers_no_mqtt_bootstrap_keys(string from)
    {
        var wl = ValidWorkload($$"""
            "env": [ { "name": "X", "from": "{{from}}" } ]
            """);

        ValidateWithReeve(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownBootstrapKey &&
            e.Path == "deployment.workloads[0].env[0].from");
    }

    [Theory]
    [InlineData("bootstrap:gatewayUrl")]
    [InlineData("bootstrap:trustedCaCertificates")]
    public void Rule18_a_host_bootstrap_key_is_unknown_without_the_hosts_validator(string from)
    {
        var wl = ValidWorkload($$"""
            "env": [ { "name": "X", "from": "{{from}}" } ]
            """);

        Validate(wl).Should().Contain(e => e.Code == DeploymentValidationCodes.UnknownBootstrapKey);
    }

    [Fact]
    public void Rule18_workload_host_for_existing_sibling_is_accepted()
    {
        var wlA = ValidWorkload("""
            "env": [ { "name": "PEER", "from": "bootstrap:workloadHost:sibling" } ]
            """);
        var wlB = ValidWorkload().Replace("\"id\": \"adapter\"", "\"id\": \"sibling\"");
        Validate(wlA, wlB).Should().NotContain(e => e.Code == DeploymentValidationCodes.UnknownBootstrapKey);
    }

    [Fact]
    public void Rule18_workload_host_for_missing_sibling_errors()
    {
        var wl = ValidWorkload("""
            "env": [ { "name": "PEER", "from": "bootstrap:workloadHost:ghost" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownBootstrapKey &&
            e.Path == "deployment.workloads[0].env[0].from");
    }

    [Fact]
    public void Rule19_well_formed_patch_is_accepted()
    {
        var wl = ValidWorkload("""
            "unsupportedPodPatch": [ { "op": "add", "path": "/spec/hostPID", "value": true } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidJsonPatch);
    }

    [Fact]
    public void Rule19_patch_bad_op_errors()
    {
        var wl = ValidWorkload("""
            "unsupportedPodPatch": [ { "op": "frobnicate", "path": "/spec/hostPID", "value": true } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidJsonPatch &&
            e.Path == "deployment.workloads[0].unsupportedPodPatch[0].op");
    }

    [Fact]
    public void Rule19_patch_non_pointer_path_errors()
    {
        var wl = ValidWorkload("""
            "unsupportedPodPatch": [ { "op": "add", "path": "spec/hostPID", "value": true } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidJsonPatch &&
            e.Path == "deployment.workloads[0].unsupportedPodPatch[0].path");
    }

    [Fact]
    public void Rule19_patch_add_missing_value_errors()
    {
        var wl = ValidWorkload("""
            "unsupportedPodPatch": [ { "op": "add", "path": "/spec/hostPID" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidJsonPatch &&
            e.Path == "deployment.workloads[0].unsupportedPodPatch[0]");
    }

    [Fact]
    public void Rule19_patch_move_missing_from_errors()
    {
        var wl = ValidWorkload("""
            "unsupportedPodPatch": [ { "op": "move", "path": "/spec/a" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidJsonPatch &&
            e.Path == "deployment.workloads[0].unsupportedPodPatch[0]");
    }

    [Fact]
    public void Rule20_dbus_service_without_name_errors()
    {
        var wl = ValidWorkload("""
            "hostRequirements": [ { "kind": "dbus-service", "description": "BlueZ" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.MissingHostRequirementName &&
            e.Path == "deployment.workloads[0].hostRequirements[0]");
    }

    [Fact]
    public void Rule20_udev_serial_without_name_is_fine()
    {
        var wl = ValidWorkload("""
            "hostRequirements": [ { "kind": "udev-serial", "description": "stick" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.MissingHostRequirementName);
    }

    [Fact]
    public void Rule21_bad_resources_cpu_quantity_errors()
    {
        var wl = ValidWorkload("""
            "resources": { "requests": { "cpu": "lots", "memory": "256Mi" } }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidQuantity &&
            e.Path == "deployment.workloads[0].resources.requests.cpu");
    }

    [Fact]
    public void Rule21_bad_resources_limits_memory_quantity_errors()
    {
        var wl = ValidWorkload("""
            "resources": { "limits": { "memory": "512MB" } }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidQuantity &&
            e.Path == "deployment.workloads[0].resources.limits.memory");
    }

    [Fact]
    public void Rule22_multiple_distinct_violations_are_all_collected()
    {
        var wl = """
        {
          "id": "BAD_ID",
          "displayName": "W",
          "image": { "ref": "registry.example.com/reeve/x:tag", "digest": "nope" },
          "kind": "per-node",
          "volumes": [ { "id": "v", "mountPath": "/v", "size": "1Gi", "criticality": "cache" } ],
          "health": { "mode": "container" },
          "extensions": { "reeve": { "protocol": { "version": "x", "minSupported": "1" } } },
          "env": [ { "name": "A", "from": "parameter:ghost" }, { "name": "B", "from": "bootstrap:mqttUri" } ],
          "surpriseKey": 1
        }
        """;
        var errors = Validate(wl);

        var codes = errors.Select(e => e.Code).ToHashSet();
        codes.Should().Contain(new[]
        {
            DeploymentValidationCodes.InvalidWorkloadId,
            DeploymentValidationCodes.ImageRefHasTag,
            DeploymentValidationCodes.InvalidImageDigest,
            DeploymentValidationCodes.PerNodeVolumesForbidden,
            DeploymentValidationCodes.UndeclaredParameterReference,
            DeploymentValidationCodes.UnknownBootstrapKey,
            DeploymentValidationCodes.UnknownKey,
        });
        codes.Count.Should().BeGreaterThan(5);
    }

    [Fact]
    public void Rule23_unknown_top_level_deployment_key_errors()
    {
        var json = """{ "schemaVersion": 1, "workloads": [], "mystery": true }""";
        ValidateJson(json).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownKey && e.Path == "deployment.mystery");
    }

    [Fact]
    public void Rule23_unknown_workload_key_errors()
    {
        var wl = ValidWorkload("\"totallyUnknownKey\": true");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownKey &&
            e.Path == "deployment.workloads[0].totallyUnknownKey");
    }

    [Fact]
    public void Rule23_unknown_nested_key_in_image_errors()
    {
        var wl = ValidWorkload().Replace(
            $"\"image\": {{ \"ref\": \"registry.example.com/reeve/adapter\", \"digest\": \"{GoodDigest}\" }}",
            $"\"image\": {{ \"ref\": \"registry.example.com/reeve/adapter\", \"digest\": \"{GoodDigest}\", \"bogus\": 1 }}");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownKey &&
            e.Path == "deployment.workloads[0].image.bogus");
    }

    [Fact]
    public void Rule23_unknown_key_in_health_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }",
            "\"health\": { \"mode\": \"container\", \"sneaky\": true }");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownKey &&
            e.Path == "deployment.workloads[0].health.sneaky");
    }


    [Fact]
    public void valid_config_map_mount_parses_zero_error()
    {
        var wl = ValidWorkload("""
            "configMapMount": [ { "mountPath": "/etc/matter/paa", "parameter": "paaConfigMapName" } ],
            "parameters": [ { "name": "paaConfigMapName", "type": "text" } ]
            """);
        Validate(wl).Should().BeEmpty();
    }

    [Fact]
    public void config_map_mount_undeclared_parameter_errors()
    {
        var wl = ValidWorkload("""
            "configMapMount": [ { "mountPath": "/etc/matter/paa", "parameter": "ghostCm" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UndeclaredParameterReference &&
            e.Path == "deployment.workloads[0].configMapMount[0].parameter");
    }

    [Fact]
    public void config_map_mount_relative_path_errors()
    {
        var wl = ValidWorkload("""
            "configMapMount": [ { "mountPath": "etc/matter/paa", "parameter": "paaConfigMapName" } ],
            "parameters": [ { "name": "paaConfigMapName", "type": "text" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidConfigMapMountPath &&
            e.Path == "deployment.workloads[0].configMapMount[0].mountPath");
    }

    [Fact]
    public void config_map_mount_duplicate_mount_path_errors()
    {
        var wl = ValidWorkload("""
            "configMapMount": [
              { "mountPath": "/etc/matter/paa", "parameter": "cmA" },
              { "mountPath": "/etc/matter/paa", "parameter": "cmB" }
            ],
            "parameters": [ { "name": "cmA", "type": "text" }, { "name": "cmB", "type": "text" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DuplicateConfigMapMountPath &&
            e.Path == "deployment.workloads[0].configMapMount");
    }

    [Fact]
    public void config_map_mount_reserved_parameter_is_rejected()
    {
        var wl = ValidWorkload("""
            "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ],
            "configMapMount": [ { "mountPath": "/etc/cfg", "parameter": "existingClaim.data" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.ConfigMapParameterNotText &&
            e.Path == "deployment.workloads[0].configMapMount[0].parameter");
    }

    [Fact]
    public void privileged_as_string_is_a_wrong_type_error()
    {
        var wl = ValidWorkload("""
            "privileges": { "privileged": "true" }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].privileges.privileged");
    }

    [Fact]
    public void hostNetwork_as_string_is_a_wrong_type_error()
    {
        var wl = ValidWorkload("""
            "network": { "hostNetwork": "yes" }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].network.hostNetwork");
    }

    [Fact]
    public void optional_string_wrong_type_is_a_wrong_type_error()
    {
        var wl = ValidWorkload().Replace(
            $"\"image\": {{ \"ref\": \"registry.example.com/reeve/adapter\", \"digest\": \"{GoodDigest}\" }}",
            $"\"image\": {{ \"ref\": \"registry.example.com/reeve/adapter\", \"digest\": \"{GoodDigest}\", \"tag\": 123 }}");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].image.tag");
    }

    [Fact]
    public void container_health_with_adapter_fields_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }",
            "\"health\": { \"mode\": \"container\", \"heartbeatSeconds\": 17 }");
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidHealthShape &&
            e.Path.StartsWith("deployment.workloads[0].health"));
    }

    [Fact]
    public void container_health_stays_zero_error_when_clean()
    {
        Validate(ValidWorkload()).Should().BeEmpty();
    }

    [Fact]
    public void empty_workloads_array_errors()
    {
        ValidateJson("""{ "schemaVersion": 1, "workloads": [] }""")
            .Should().Contain(e =>
                e.Code == DeploymentValidationCodes.NoWorkloads &&
                e.Path == "deployment.workloads");
    }

    [Fact]
    public void boolean_default_not_a_bool_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "b", "type": "boolean", "default": "notabool" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void boolean_default_true_is_fine()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "b", "type": "boolean", "default": true } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidParameterDefault);
    }

    [Fact]
    public void storage_size_default_bad_quantity_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "s", "type": "storageSize", "default": "64 Gi" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void storage_size_default_valid_quantity_is_fine()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "s", "type": "storageSize", "default": "64Gi" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidParameterDefault);
    }


    [Fact]
    public void device_param_of_type_text_is_rejected()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [ { "parameter": "p" } ] },
            "parameters": [ { "name": "p", "type": "text", "default": "/etc/passwd" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DeviceParameterNotDevicePath &&
            e.Path == "deployment.workloads[0].privileges.devices[0].parameter");
    }

    [Fact]
    public void device_param_of_type_device_path_with_dev_default_is_fine()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [ { "parameter": "serialPort" } ] },
            "parameters": [ { "name": "serialPort", "type": "devicePath", "default": "/dev/ttyUSB0" } ]
            """);
        Validate(wl).Should().NotContain(e =>
            e.Code == DeploymentValidationCodes.DeviceParameterNotDevicePath ||
            e.Code == DeploymentValidationCodes.DisallowedPathPrefix);
    }

    [Fact]
    public void device_param_device_path_with_etc_default_still_hits_dev_allowlist()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [ { "parameter": "serialPort" } ] },
            "parameters": [ { "name": "serialPort", "type": "devicePath", "default": "/etc/x" } ]
            """);
        var errors = Validate(wl);
        errors.Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DisallowedPathPrefix &&
            e.Path == "deployment.workloads[0].parameters[0].default");
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.DeviceParameterNotDevicePath);
    }

    [Fact]
    public void device_param_referencing_reserved_synthesized_name_is_rejected()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostDbus": true, "devices": [ { "parameter": "dbusHostPath" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DeviceParameterNotDevicePath &&
            e.Path == "deployment.workloads[0].privileges.devices[0].parameter");
    }

    [Fact]
    public void device_param_referencing_undeclared_name_still_reports_undeclared()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [ { "parameter": "ghostPort" } ] }
            """);
        var errors = Validate(wl);
        errors.Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UndeclaredParameterReference &&
            e.Path == "deployment.workloads[0].privileges.devices[0].parameter");
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.DeviceParameterNotDevicePath);
    }

    [Fact]
    public void two_device_slots_binding_the_same_parameter_is_rejected()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [
                { "parameter": "acc", "maxCount": 2 },
                { "parameter": "acc", "maxCount": 3 }
            ] },
            "parameters": [ { "name": "acc", "type": "devicePath" } ]
            """);
        Validate(wl).Should().ContainSingle(e =>
            e.Code == DeploymentValidationCodes.DuplicateDeviceParameter &&
            e.Path == "deployment.workloads[0].privileges.devices");
    }

    [Fact]
    public void two_device_slots_binding_distinct_parameters_is_fine()
    {
        var wl = ValidWorkload("""
            "privileges": { "devices": [
                { "parameter": "acc" },
                { "parameter": "stick" }
            ] },
            "parameters": [
                { "name": "acc", "type": "devicePath" },
                { "name": "stick", "type": "devicePath" }
            ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.DuplicateDeviceParameter);
    }

    [Fact]
    public void HostPaths_valid_sys_mount_has_no_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostPaths": [ { "parameter": "usbSys", "mountPath": "/host/sys/bus/usb" } ] },
            "parameters": [ { "name": "usbSys", "type": "hostPath", "default": "/sys/bus/usb" } ]
            """);
        Validate(wl).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/etc")]
    [InlineData("/etc/passwd")]
    [InlineData("/sys/../etc")]
    [InlineData("/home/user")]
    public void HostPaths_param_default_outside_allowlist_errors(string badDefault)
    {
        var wl = ValidWorkload($$"""
            "privileges": { "hostPaths": [ { "parameter": "hp", "mountPath": "/host/x" } ] },
            "parameters": [ { "name": "hp", "type": "hostPath", "default": "{{badDefault}}" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.DisallowedPathPrefix &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void HostPaths_param_of_type_text_is_rejected_as_not_hostPath()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostPaths": [ { "parameter": "p", "mountPath": "/host/x" } ] },
            "parameters": [ { "name": "p", "type": "text", "default": "/etc/passwd" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.HostPathParameterNotHostPath &&
            e.Path == "deployment.workloads[0].privileges.hostPaths[0].parameter");
    }

    [Fact]
    public void HostPaths_param_referencing_reserved_synthesized_name_is_rejected()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostDbus": true, "hostPaths": [ { "parameter": "dbusHostPath", "mountPath": "/host/x" } ] }
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.HostPathParameterNotHostPath &&
            e.Path == "deployment.workloads[0].privileges.hostPaths[0].parameter");
    }

    [Fact]
    public void HostPaths_param_referencing_undeclared_name_reports_undeclared_not_type()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostPaths": [ { "parameter": "ghost", "mountPath": "/host/x" } ] }
            """);
        var errors = Validate(wl);
        errors.Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UndeclaredParameterReference &&
            e.Path == "deployment.workloads[0].privileges.hostPaths[0].parameter");
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.HostPathParameterNotHostPath);
    }

    [Fact]
    public void HostPaths_relative_mount_path_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostPaths": [ { "parameter": "hp", "mountPath": "relative/x" } ] },
            "parameters": [ { "name": "hp", "type": "hostPath", "default": "/sys/bus/usb" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidHostPathMountPath &&
            e.Path == "deployment.workloads[0].privileges.hostPaths[0].mountPath");
    }

    [Fact]
    public void HostPaths_duplicate_mount_path_errors()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostPaths": [
              { "parameter": "a", "mountPath": "/host/x" },
              { "parameter": "b", "mountPath": "/host/x" }
            ] },
            "parameters": [
              { "name": "a", "type": "hostPath", "default": "/sys/a" },
              { "name": "b", "type": "hostPath", "default": "/proc/b" }
            ]
            """);
        Validate(wl).Should().Contain(e => e.Code == DeploymentValidationCodes.DuplicateHostPathMountPath);
    }

    [Fact]
    public void HostPaths_readOnly_field_is_an_unknown_key_rejection()
    {
        var wl = ValidWorkload("""
            "privileges": { "hostPaths": [ { "parameter": "hp", "mountPath": "/host/x", "readOnly": false } ] },
            "parameters": [ { "name": "hp", "type": "hostPath", "default": "/sys/bus/usb" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownKey &&
            e.Path == "deployment.workloads[0].privileges.hostPaths[0].readOnly");
    }

    [Fact]
    public void object_default_is_a_wrong_type_error()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "p", "type": "text", "default": { "a": 1 } } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void array_default_is_a_wrong_type_error()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "p", "type": "text", "default": [1, 2] } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.WrongType &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void null_default_is_treated_as_no_default()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "n", "type": "integer", "default": null } ]
            """);
        Validate(wl).Should().NotContain(e =>
            e.Code == DeploymentValidationCodes.WrongType ||
            e.Code == DeploymentValidationCodes.InvalidParameterDefault);
    }

    [Fact]
    public void float_default_for_integer_param_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "n", "type": "integer", "default": 1.5 } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void float_default_for_text_param_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "t", "type": "text", "default": 1.5 } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void integer_default_for_text_param_errors()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "t", "type": "text", "default": 5 } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault &&
            e.Path == "deployment.workloads[0].parameters[0].default");
    }

    [Fact]
    public void string_default_for_text_param_is_fine()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "t", "type": "text", "default": "hci0" } ]
            """);
        Validate(wl).Should().NotContain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault ||
            e.Code == DeploymentValidationCodes.WrongType);
    }

    [Fact]
    public void integer_default_for_integer_param_is_fine()
    {
        var wl = ValidWorkload("""
            "parameters": [ { "name": "n", "type": "integer", "default": -90 } ]
            """);
        Validate(wl).Should().NotContain(e =>
            e.Code == DeploymentValidationCodes.InvalidParameterDefault ||
            e.Code == DeploymentValidationCodes.WrongType);
    }

    [Fact]
    public void stray_from_with_bad_pointer_on_add_errors()
    {
        var wl = ValidWorkload("""
            "unsupportedPodPatch": [ { "op": "add", "path": "/spec/hostPID", "value": true, "from": "not-a-pointer" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidJsonPatch &&
            e.Path == "deployment.workloads[0].unsupportedPodPatch[0].from");
    }

    [Fact]
    public void stray_valid_from_on_add_is_fine()
    {
        var wl = ValidWorkload("""
            "unsupportedPodPatch": [ { "op": "add", "path": "/spec/hostPID", "value": true, "from": "/spec/x" } ]
            """);
        Validate(wl).Should().NotContain(e => e.Code == DeploymentValidationCodes.InvalidJsonPatch);
    }

    [Fact]
    public void config_map_mount_non_text_parameter_is_rejected()
    {
        var wl = ValidWorkload("""
            "configMapMount": [ { "mountPath": "/etc/cfg", "parameter": "p" } ],
            "parameters": [ { "name": "p", "type": "integer" } ]
            """);
        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.ConfigMapParameterNotText &&
            e.Path == "deployment.workloads[0].configMapMount[0].parameter");
    }

    [Fact]
    public void config_map_mount_declared_text_parameter_is_fine()
    {
        var wl = ValidWorkload("""
            "configMapMount": [ { "mountPath": "/etc/matter/paa", "parameter": "paaConfigMapName" } ],
            "parameters": [ { "name": "paaConfigMapName", "type": "text" } ]
            """);
        Validate(wl).Should().NotContain(e =>
            e.Code == DeploymentValidationCodes.ConfigMapParameterNotText ||
            e.Code == DeploymentValidationCodes.UndeclaredParameterReference);
    }

    [Fact]
    public void wrong_typed_heartbeat_emits_only_the_type_error()
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }",
            "\"health\": { \"mode\": \"adapter-session\", \"heartbeatSeconds\": \"soon\" }");
        var errors = Validate(wl).Where(e => e.Path == "deployment.workloads[0].health.heartbeatSeconds").ToList();
        errors.Should().ContainSingle();
        errors[0].Code.Should().Be(DeploymentValidationCodes.WrongType);
    }
}
