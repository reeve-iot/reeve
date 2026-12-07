using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Loading;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ManifestDeclarationParseTests
{
    private const string ExternalDeployment = """
    {
      "schemaVersion": 1,
      "workloads": [
        {
          "id": "agent",
          "displayName": "Agent",
          "image": { "ref": "registry.example.com/acme/agent", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
          "kind": "service",
          "health": { "mode": "container" },
          "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
        }
      ]
    }
    """;

    private static JsonObject Native(PluginDeclaration? declaration)
    {
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = "acme-foo",
            ["displayName"] = "Acme Foo",
            ["version"] = "1.0.0",
            ["loader"] = "native",
            ["dllAssetName"] = "AcmeFoo.dll",
            ["sha256"] = new string('a', 64),
            ["permissions"] = new JsonArray("http.outbound"),
            ["hosts"] = new JsonArray("example.org"),
            ["deployment"] = JsonNode.Parse(ExternalDeployment),
        };
        if (declaration is not null)
        {
            manifest[PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(declaration);
        }

        return manifest;
    }

    private static PluginFactoryDescriptor Factory(
        IReadOnlyList<PluginConfigField>? schema = null,
        IReadOnlyList<string>? permissions = null,
        IReadOnlyList<string>? hosts = null,
        string displayName = "Acme Foo") =>
        new(
            displayName,
            "Foo",
            PluginCategory.Input,
            schema ?? [new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null)],
            [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["service"] = "_foo._tcp" })],
            permissions ?? [PluginPermissions.HttpOutbound],
            ["Light"],
            hosts ?? ["example.org"],
            false);

    private static PluginDeclaration Declaration(PluginFactoryDescriptor? factory) =>
        new(PluginDeclarationSchema.Current, factory, new PluginPartsDescriptor([], [], []));

    private static PluginRepositoryService.ManifestDocument Parse(JsonObject manifest) =>
        PluginRepositoryService.ParseManifest(manifest.ToJsonString());

    [Fact]
    public void A_manifest_without_a_declaration_parses_as_before()
    {
        var parsed = Parse(Native(null));

        parsed.Declared.Should().BeNull();
        parsed.DeclaredProblem.Should().BeNull();
        parsed.Deployment.Should().NotBeNull();
    }

    [Fact]
    public void The_gate_refuses_a_native_manifest_without_a_declaration()
    {
        var act = () => PluginRepositoryService.RefuseDeclarationProblem(Parse(Native(null)));

        var refusal = act.Should().Throw<Reeve.Application.Plugins.PluginInstallFailedException>().Which;
        refusal.Reason.Should().Be("declaration_missing");
        refusal.Message.Should().Contain("acme-foo").And.Contain("Update it");
    }

    [Fact]
    public void The_gate_refuses_a_declaration_with_a_problem()
    {
        var field = new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null);

        var act = () => PluginRepositoryService.RefuseDeclarationProblem(Parse(Native(Declaration(Factory(schema: [field, field])))));

        act.Should().Throw<Reeve.Application.Plugins.PluginInstallFailedException>().Which.Reason.Should().Be("invalid_declaration");
    }

    [Fact]
    public void The_gate_admits_a_declared_native_manifest_and_a_wasm_manifest_without_one()
    {
        var wasm = new JsonObject
        {
            ["pluginTypeId"] = "acme-wasm",
            ["displayName"] = "Acme Wasm",
            ["version"] = "1.0.0",
            ["loader"] = "wasm",
            ["moduleAssetName"] = "plugin.wasm",
            ["abiVersion"] = "1.0.0",
            ["sha256"] = new string('a', 64),
        };

        PluginRepositoryService.RefuseDeclarationProblem(Parse(Native(Declaration(Factory()))));
        PluginRepositoryService.RefuseDeclarationProblem(Parse(wasm));
    }

    [Theory]
    [InlineData("PluginForPool", "pool-fixture-json")]
    [InlineData("PluginWithBlocksOnly", "blocks-only")]
    public void A_manifest_the_helper_wrote_parses_with_what_the_code_declares(string fixture, string pluginTypeId)
    {
        var assemblyPath = PoolFixtureAssemblies.PathOf(fixture);
        var described = new PluginTypeDescriber().Describe(assemblyPath, pluginTypeId);

        var parsed = Parse(DeclaredManifests.Of(assemblyPath, pluginTypeId));

        parsed.DeclaredProblem.Should().BeNull();
        parsed.Declared.Should().NotBeNull();
        PluginDeclarations.FirstDifference(PluginDeclarations.Of(described), parsed.Declared!).Should().BeNull();
    }

    [Fact]
    public void A_declaration_whose_hosts_lack_the_host_scoped_permission_is_a_problem()
    {
        var parsed = Parse(DeclaredManifests.Of(
            PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-fixture",
            adjust: descriptor => descriptor with { Factory = descriptor.Factory! with { RequestedPermissions = ["devices.read"] } }));

        parsed.Declared.Should().BeNull();
        parsed.DeclaredProblem.Should().Contain("RequestedHosts");
        parsed.PluginTypeId.Should().Be("pool-fixture");
    }

    [Fact]
    public void A_declaration_over_a_bound_is_a_problem_and_the_rest_of_the_manifest_parses()
    {
        var without = Parse(Native(null));
        var manifest = Native(Declaration(Factory()));
        manifest[PluginDeclarationSchema.Member]!["factory"]!["displayName"] = new string('x', 2049);

        var parsed = Parse(manifest);

        parsed.Declared.Should().BeNull();
        parsed.DeclaredProblem.Should().Contain("declared.factory.displayName");
        parsed.Permissions.Should().BeEquivalentTo(without.Permissions);
        parsed.Deployment.Should().NotBeNull();
        parsed.Deployment!.Workloads.Select(workload => workload.Id).Should().Equal(without.Deployment!.Workloads.Select(workload => workload.Id));
    }

    [Fact]
    public void A_declaration_with_a_duplicate_config_field_is_a_problem()
    {
        var field = new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null);

        var parsed = Parse(Native(Declaration(Factory(schema: [field, field]))));

        parsed.Declared.Should().BeNull();
        parsed.DeclaredProblem.Should().Contain("Duplicate").And.Contain("host");
    }

    [Fact]
    public void A_declaration_with_an_unknown_requested_permission_is_a_problem()
    {
        var parsed = Parse(Native(Declaration(Factory(permissions: [PluginPermissions.HttpOutbound, "not.a.permission"]))));

        parsed.Declared.Should().BeNull();
        parsed.DeclaredProblem.Should().Contain("unknown permission code");
    }

    [Fact]
    public void A_wasm_manifest_with_a_declaration_carries_a_problem()
    {
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = "acme-wasm",
            ["displayName"] = "Acme Wasm",
            ["version"] = "1.0.0",
            ["loader"] = "wasm",
            ["moduleAssetName"] = "plugin.wasm",
            ["abiVersion"] = "1.0.0",
            ["sha256"] = new string('a', 64),
            [PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(Declaration(Factory())),
        };

        var parsed = Parse(manifest);

        parsed.Declared.Should().BeNull();
        parsed.DeclaredProblem.Should().Be("A WASM plugin declares nothing in its manifest.");
        parsed.PluginTypeId.Should().Be("acme-wasm");
    }

    [Fact]
    public void A_later_schema_version_with_unknown_members_parses()
    {
        var manifest = Native(Declaration(Factory()));
        var section = manifest[PluginDeclarationSchema.Member]!;
        section["schemaVersion"] = PluginDeclarationSchema.Current + 1;
        section["future"] = new JsonObject { ["member"] = 1 };
        section["factory"]!["alsoFuture"] = "x";

        var parsed = Parse(manifest);

        parsed.DeclaredProblem.Should().BeNull();
        parsed.Declared.Should().NotBeNull();
        parsed.Declared!.SchemaVersion.Should().Be(PluginDeclarationSchema.Current);
        PluginDeclarations.FirstDifference(Declaration(Factory()), parsed.Declared).Should().BeNull();
    }

    [Fact]
    public void A_manifest_over_one_mebibyte_still_parses()
    {
        var manifest = Native(Declaration(Factory()));
        manifest["padding"] = new string('p', (int)Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes + 1);

        var parsed = Parse(manifest);

        parsed.DeclaredProblem.Should().BeNull();
        parsed.Declared.Should().NotBeNull();
        parsed.PluginTypeId.Should().Be("acme-foo");
    }
}
