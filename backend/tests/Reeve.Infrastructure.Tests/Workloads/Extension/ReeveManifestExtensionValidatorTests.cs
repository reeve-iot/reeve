using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Manifest;
using static Reeve.Infrastructure.Tests.Workloads.Extension.ReeveValidatorCorpus;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.Extension;

public sealed class ReeveManifestExtensionValidatorTests
{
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

    private static IReadOnlyList<DeploymentValidationError> Validate(params string[] workloads)
        => ReeveValidatorCorpus.Parse(Wrap(workloads), ReeveManifestExtensionValidator.Registered);

    private static DeploymentManifest ParseManifest(string workload, out IReadOnlyList<DeploymentValidationError> errors)
    {
        using var doc = JsonDocument.Parse(Wrap(workload));
        return DeploymentManifestParser.Parse(doc.RootElement, ReeveManifestExtensionValidator.Registered, out errors)!;
    }

    [Fact]
    public void A_valid_workload_parses_clean()
    {
        Validate(ValidWorkload()).Should().BeEmpty();
    }

    [Fact]
    public void Rule13_non_numeric_protocol_version_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }",
            "\"protocol\": { \"version\": \"1.0-beta\", \"minSupported\": \"1\" }");
        Validate(wl).Should().Contain(e =>
            e.Code == ReeveDeploymentValidationCodes.InvalidProtocolVersion &&
            e.Path == "deployment.workloads[0].extensions.reeve.protocol.version");
    }

    [Fact]
    public void Rule13_min_supported_above_version_errors()
    {
        var wl = ValidWorkload().Replace(
            "\"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }",
            "\"protocol\": { \"version\": \"1\", \"minSupported\": \"2\" }");
        Validate(wl).Should().Contain(e =>
            e.Code == ReeveDeploymentValidationCodes.ProtocolFloorAboveVersion &&
            e.Path == "deployment.workloads[0].extensions.reeve.protocol.minSupported");
    }

    [Fact]
    public void Rule13b_a_declared_pair_contract_is_accepted_alongside_an_unchanged_session_protocol()
    {
        var manifest = ParseManifest(ValidWorkload(reeveExtra: ", \"apiSchema\": \"2\""), out var errors);

        errors.Should().BeEmpty();
        var reeve = ReeveWorkloadExtension.Read(manifest.Workloads[0].Extensions);
        reeve.ApiSchema.Should().Be("2");
        reeve.Protocol.Version.Should().Be("1", "the session envelope is untouched by a pair-contract bump");
    }

    [Fact]
    public void Rule13b_non_numeric_api_schema_errors()
    {
        Validate(ValidWorkload(reeveExtra: ", \"apiSchema\": \"v2-beta\"")).Should().Contain(e =>
            e.Code == ReeveDeploymentValidationCodes.InvalidApiSchema &&
            e.Path == "deployment.workloads[0].extensions.reeve.apiSchema");
    }

    [Fact]
    public void Rule13b_a_dotted_pair_contract_errors_even_though_a_dotted_protocol_version_is_legal()
    {
        var dottedProtocolIsFine = Validate(ValidWorkload().Replace(
            "\"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }",
            "\"protocol\": { \"version\": \"1.2\", \"minSupported\": \"1.2\" }"));
        dottedProtocolIsFine.Should().BeEmpty("the session axis orders component-wise and accepts 1.2");

        Validate(ValidWorkload(reeveExtra: ", \"apiSchema\": \"1.2\"")).Should().Contain(e =>
            e.Code == ReeveDeploymentValidationCodes.InvalidApiSchema &&
            e.Path == "deployment.workloads[0].extensions.reeve.apiSchema");
    }

    [Fact]
    public void Rule13b_omitting_the_pair_contract_is_valid_and_stays_undeclared()
    {
        var manifest = ParseManifest(ValidWorkload(), out var errors);

        errors.Should().BeEmpty();
        ReeveWorkloadExtension.Read(manifest.Workloads[0].Extensions).ApiSchema.Should().BeNull();
    }

    [Fact]
    public void overlong_protocol_version_component_errors_not_throws()
    {
        var wl = ValidWorkload().Replace(
            "\"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }",
            "\"protocol\": { \"version\": \"1\", \"minSupported\": \"99999999999999999999\" }");

        IReadOnlyList<DeploymentValidationError> errors = null!;
        var act = () => errors = Validate(wl);

        act.Should().NotThrow("protocol version validation must never throw on hostile input (fail-closed)");
        errors.Should().Contain(e =>
            e.Code == ReeveDeploymentValidationCodes.InvalidProtocolVersion &&
            e.Path == "deployment.workloads[0].extensions.reeve.protocol.minSupported");
    }

    [Fact]
    public void The_registered_set_declares_each_namespace_once()
    {
        ReeveManifestExtensionValidator.Registered.Select(v => v.Namespace).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("")]
    [InlineData(", \"extensions\": {}")]
    [InlineData(", \"extensions\": null")]
    [InlineData(", \"extensions\": { \"acme\": { \"anything\": 1 } }")]
    [InlineData(", \"extensions\": { \"Reeve\": { \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" } } }")]
    [InlineData(", \"extensions\": { \"reve\": { \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" } } }")]
    public void A_workload_that_does_not_declare_the_reeve_namespace_is_refused(string extensionsJson)
    {
        var wl = $$"""
            {
              "id": "adapter",
              "displayName": "Adapter",
              "image": { "ref": "registry.example.com/reeve/adapter", "digest": "{{GoodDigest}}" },
              "kind": "service",
              "health": { "mode": "container" }{{extensionsJson}}
            }
            """;

        Validate(wl).Should().ContainSingle(e =>
            e.Code == DeploymentValidationCodes.MissingExtensionNamespace &&
            e.Path == "deployment.workloads[0].extensions.reeve");
    }

    [Theory]
    [InlineData("\"extensions\": { \"reeve\": 5 }")]
    [InlineData("\"extensions\": []")]
    public void A_malformed_namespace_is_ONE_error_and_never_also_reported_as_missing(string extensionsJson)
    {
        var wl = $$"""
            {
              "id": "adapter",
              "displayName": "Adapter",
              "image": { "ref": "registry.example.com/reeve/adapter", "digest": "{{GoodDigest}}" },
              "kind": "service",
              "health": { "mode": "container" },
              {{extensionsJson}}
            }
            """;

        var errors = Validate(wl);

        errors.Should().ContainSingle(e => e.Code == DeploymentValidationCodes.InvalidExtensionShape);
        errors.Should().NotContain(e => e.Code == DeploymentValidationCodes.MissingExtensionNamespace);
    }

    [Fact]
    public void A_namespace_declared_twice_is_an_error_naming_the_object_that_survives()
    {
        var wl = ValidWorkload().Replace(
            "\"extensions\": { \"reeve\": { \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" } } }",
            "\"extensions\": { \"reeve\": { \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" } }, "
            + "\"reeve\": { \"protocol\": { \"version\": \"9\", \"minSupported\": \"9\" } } }");

        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.InvalidExtensionShape &&
            e.Path == "deployment.workloads[0].extensions.reeve" &&
            e.Message.Contains("only the first", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{ \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }, \"apiSchemaa\": \"2\" }", "UNKNOWN_KEY", "extensions.reeve.apiSchemaa")]
    [InlineData("{ \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\", \"floor\": \"1\" } }", "UNKNOWN_KEY", "extensions.reeve.protocol.floor")]
    [InlineData("{ }", "MISSING_FIELD", "extensions.reeve.protocol")]
    [InlineData("{ \"protocol\": null }", "MISSING_FIELD", "extensions.reeve.protocol")]
    [InlineData("{ \"protocol\": \"1\" }", "WRONG_TYPE", "extensions.reeve.protocol")]
    [InlineData("{ \"protocol\": { \"minSupported\": \"1\" } }", "MISSING_FIELD", "extensions.reeve.protocol.version")]
    [InlineData("{ \"protocol\": { \"version\": 1, \"minSupported\": \"1\" } }", "WRONG_TYPE", "extensions.reeve.protocol.version")]
    [InlineData("{ \"protocol\": { \"version\": \"\", \"minSupported\": \"1\" } }", "MISSING_FIELD", "extensions.reeve.protocol.version")]
    [InlineData("{ \"protocol\": { \"version\": \"1\", \"minSupported\": \"\" } }", "MISSING_FIELD", "extensions.reeve.protocol.minSupported")]
    [InlineData("{ \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }, \"apiSchema\": 2 }", "WRONG_TYPE", "extensions.reeve.apiSchema")]
    public void The_namespace_shape_is_judged_key_by_key(string reeveJson, string codeSuffix, string pathSuffix)
    {
        var wl = ValidWorkload().Replace(
            "{ \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" } }", reeveJson);

        Validate(wl).Should().Contain(e =>
            e.Code == "DEPLOYMENT_" + codeSuffix && e.Path == "deployment.workloads[0]." + pathSuffix);
    }

    [Fact]
    public void An_empty_protocol_token_is_refused_at_PUBLISH_time_rather_than_parking_every_later_update()
    {
        var wl = ValidWorkload().Replace(
            "\"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }",
            "\"protocol\": { \"version\": \"\", \"minSupported\": \"\" }");

        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.MissingField &&
            e.Path == "deployment.workloads[0].extensions.reeve.protocol.version");
    }

    [Fact]
    public void An_explicit_null_pair_contract_is_undeclared_not_an_error()
    {
        var manifest = ParseManifest(ValidWorkload(reeveExtra: ", \"apiSchema\": null"), out var errors);

        errors.Should().BeEmpty();
        ReeveWorkloadExtension.Read(manifest.Workloads[0].Extensions).ApiSchema.Should().BeNull();
    }

    [Theory]
    [InlineData("container")]
    [InlineData("http")]
    [InlineData("adapter-session")]
    public void Every_mode_this_host_understands_is_accepted(string mode)
    {
        var body = mode == "http" ? "\"http\": { \"port\": 8080 }, " : string.Empty;
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }", $"\"health\": {{ {body}\"mode\": \"{mode}\" }}");

        Validate(wl).Should().BeEmpty();
    }

    [Theory]
    [InlineData("adaptersession")]
    [InlineData("adapter_session")]
    [InlineData("Http")]
    [InlineData(" http ")]
    public void A_mode_this_host_cannot_honour_is_refused_rather_than_carried(string mode)
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }", $"\"health\": {{ \"mode\": \"{mode}\" }}");

        Validate(wl).Should().Contain(e =>
            e.Code == DeploymentValidationCodes.UnknownEnumValue &&
            e.Path == "deployment.workloads[0].health.mode");
    }

    [Fact]
    public void The_validator_uses_Reeves_own_adapter_session_mode()
    {
        var wl = ValidWorkload().Replace(
            "\"health\": { \"mode\": \"container\" }", $"\"health\": {{ \"mode\": \"{ReeveHealthModes.AdapterSession.Value}\" }}");

        Validate(wl).Should().BeEmpty();
    }

    [Theory]
    [InlineData("{ \"acme\": { \"x\": 1 } }")]
    [InlineData("{ \"reeve\": 5 }")]
    [InlineData("{ \"reeve\": [] }")]
    [InlineData("5")]
    public void An_absent_or_malformed_namespace_reads_as_undeclared(string extensionsJson)
    {
        var extensions = JsonSerializer.Deserialize<WorkloadExtensions>(extensionsJson);

        var read = ReeveWorkloadExtension.Read(extensions);

        read.Should().BeEquivalentTo(ReeveWorkloadExtension.None);
        read.Protocol.Should().BeEquivalentTo(WorkloadProtocol.Unset);
        read.ApiSchema.Should().BeNull();
    }

    [Fact]
    public void No_extensions_at_all_read_as_undeclared()
    {
        ReeveWorkloadExtension.Read(null).Should().BeEquivalentTo(ReeveWorkloadExtension.None);
    }

    [Theory]
    [InlineData("{ \"reeve\": { } }")]
    [InlineData("{ \"reeve\": { \"protocol\": \"1\" } }")]
    [InlineData("{ \"reeve\": { \"protocol\": null } }")]
    [InlineData("{ \"reeve\": { \"protocol\": [] } }")]
    public void A_missing_or_non_object_protocol_reads_as_unset(string extensionsJson)
    {
        var read = ReeveWorkloadExtension.Read(JsonSerializer.Deserialize<WorkloadExtensions>(extensionsJson));

        read.Protocol.Version.Should().BeEmpty();
        read.Protocol.MinSupported.Should().BeEmpty();
    }

    [Fact]
    public void A_non_string_token_reads_as_blank_and_its_sibling_survives()
    {
        var read = ReeveWorkloadExtension.Read(JsonSerializer.Deserialize<WorkloadExtensions>(
            "{ \"reeve\": { \"protocol\": { \"version\": 2, \"minSupported\": \"1\" }, \"apiSchema\": \"4\" } }"));

        read.Protocol.Version.Should().BeEmpty();
        read.Protocol.MinSupported.Should().Be("1");
        read.ApiSchema.Should().Be("4");
    }

    [Fact]
    public void A_non_string_min_supported_reads_as_blank()
    {
        var read = ReeveWorkloadExtension.Read(JsonSerializer.Deserialize<WorkloadExtensions>(
            "{ \"reeve\": { \"protocol\": { \"version\": \"3\", \"minSupported\": null } } }"));

        read.Protocol.Version.Should().Be("3");
        read.Protocol.MinSupported.Should().BeEmpty();
    }

    [Theory]
    [InlineData("2")]
    [InlineData("null")]
    [InlineData("{}")]
    public void A_non_string_pair_contract_reads_as_undeclared(string apiSchemaJson)
    {
        var read = ReeveWorkloadExtension.Read(JsonSerializer.Deserialize<WorkloadExtensions>(
            "{ \"reeve\": { \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }, \"apiSchema\": " + apiSchemaJson + " } }"));

        read.ApiSchema.Should().BeNull();
        read.Protocol.Version.Should().Be("1");
    }

    [Fact]
    public void A_declared_pair_contract_becomes_the_forced_env_literal()
    {
        var manifest = ParseManifest(ValidWorkload(reeveExtra: ", \"apiSchema\": \"2\""), out _);

        var env = ReeveHostEnv.Contribute(manifest.Workloads[0]);

        var single = env.Should().ContainSingle().Subject;
        single.Name.Should().Be(ReeveHostEnv.ApiSchemaEnv);
        single.Kind.Should().Be(ResolvedEnvKind.Literal);
        single.Value.Should().Be("2");
    }

    [Fact]
    public void An_undeclared_pair_contract_contributes_no_env_at_all()
    {
        var manifest = ParseManifest(ValidWorkload(), out _);

        ReeveHostEnv.Contribute(manifest.Workloads[0]).Should().BeEmpty();
    }
}
