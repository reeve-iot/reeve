using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.PluginPackaging.Declarations;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;
using Reeve.PluginDeployment;

namespace Reeve.Api.E2E.Tests;

public class TestControllerMarketplaceManifestTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> HostValidators =
        Reeve.PluginDeployment.ReeveManifestExtensionValidator.Registered;

    private const string PluginTypeId = "acme-widget";
    private const string Version = "1.2.3";
    private const string DisplayName = "Acme Widget";
    private const string Description = "Acme Widget description";
    private const string Author = "octocat";
    private const string Capability = "lighting";

    private static string PinnedNoDeploymentManifest =>
        "{\"pluginTypeId\":\"acme-widget\",\"version\":\"1.2.3\",\"displayName\":\"Acme Widget\","
        + "\"description\":\"Acme Widget description\",\"author\":\"octocat\",\"capabilities\":[\"lighting\"],"
        + "\"dllAssetName\":\"HelloWorldPlugin.dll\",\"minSdkVersion\":\"" + Reeve.Application.Versioning.LoadedSdkVersion.Current + "\",\"sha256\":\""
        + E2EPluginFixture.StubBinarySha256Hex
        + "\"}";

    private const string DeploymentFixtureJson = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "matter-adapter",
              "displayName": "Matter adapter",
              "image": {
                "ref": "registry.example.com:5000/reeve/matter-adapter",
                "digest": "sha256:1111111111111111111111111111111111111111111111111111111111111111",
                "tag": "2.6.0",
                "platforms": ["linux/amd64", "linux/arm64"]
              },
              "kind": "service",
              "resources": {
                "requests": { "cpu": "100m", "memory": "256Mi" },
                "limits": { "memory": "512Mi" }
              },
              "network": {
                "hostNetwork": true,
                "mdns": true,
                "ipv6Required": true
              },
              "health": {
                "mode": "adapter-session",
                "heartbeatSeconds": 30
              },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
              "hostRequirements": [
                { "kind": "udev-serial", "description": "Thread radio at a stable /dev/serial/by-id path" },
                { "kind": "multicast", "description": "mDNS for Matter commissioning" }
              ],
              "env": [
                { "name": "REEVE_GATEWAY_URL", "from": "bootstrap:gatewayUrl" },
                { "name": "REEVE_WORKLOAD_TOKEN", "from": "bootstrap:workloadToken" },
                { "name": "REEVE_SPEC_HASH", "from": "bootstrap:specHash" }
              ]
            }
          ]
        }
        """;

    private static string WithoutDeclaration(string manifest)
    {
        var node = JsonNode.Parse(manifest)!.AsObject();
        Assert.True(node.Remove(PluginDeclarationSchema.Member));
        return node.ToJsonString();
    }

    private static string BuildSeedManifest(JsonElement? deployment) =>
        TestController.BuildMarketplaceManifest(
            pluginTypeId: PluginTypeId,
            version: Version,
            displayName: DisplayName,
            description: Description,
            author: Author,
            capability: Capability,
            permissions: null,
            deviceTypes: null,
            deployment: deployment);

    private static string SeedFromJsonBody(string body)
    {
        var request = JsonSerializer.Deserialize<SeedMarketplaceRepositoryRequest>(
            body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        return TestController.BuildMarketplaceManifest(
            pluginTypeId: request.PluginTypeId ?? request.Slug.Replace('/', '-'),
            version: request.Version ?? "1.0.0",
            displayName: string.IsNullOrWhiteSpace(request.DisplayName) ? request.Slug : request.DisplayName,
            description: request.Description ?? $"{request.Slug} description",
            author: request.Author ?? "octocat",
            capability: request.Capability ?? "lighting",
            permissions: request.Permissions,
            deviceTypes: request.DeviceTypes,
            deployment: request.Deployment);
    }

    [Fact]
    public void TheManifestDeclaresOneFactoryNamedAfterTheRequestAndNoParts()
    {
        using var emitted = JsonDocument.Parse(BuildSeedManifest(deployment: null));

        var reading = PluginDeclarations.Read(emitted.RootElement.GetProperty(PluginDeclarationSchema.Member));

        Assert.Null(reading.Problem);
        var factory = Assert.IsType<Reeve.PluginPackaging.Declarations.PluginFactoryDescriptor>(reading.Declaration!.Factory);
        Assert.Equal(DisplayName, factory.DisplayName);
        Assert.Equal(Description, factory.Description);
        Assert.Empty(factory.ConfigurationSchema);
        Assert.Empty(factory.RequestedPermissions);
        Assert.Empty(factory.RequestedDeviceTypes);
        Assert.Empty(factory.RequestedHosts);
        Assert.Empty(reading.Declaration.Parts.Blocks);
        Assert.Empty(reading.Declaration.Parts.Triggers);
        Assert.Empty(reading.Declaration.Parts.AlertSubscribers);
    }

    [Fact]
    public void TheGateAdmitsTheEmittedManifest()
    {
        var manifest = Reeve.Infrastructure.Plugins.PluginRepositoryService.ParseManifest(BuildSeedManifest(deployment: null));

        Reeve.Infrastructure.Plugins.PluginRepositoryService.RefuseDeclarationProblem(manifest);

        Assert.NotNull(manifest.Declared);
        Assert.Null(manifest.DeclaredProblem);
    }

    [Fact]
    public void NoDeploymentArgument_EmitsTheSameFieldsOutsideTheDeclaredSection()
    {
        var manifest = BuildSeedManifest(deployment: null);

        Assert.Equal(PinnedNoDeploymentManifest, WithoutDeclaration(manifest));
        Assert.DoesNotContain("deployment", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonBodyOmittingDeployment_EmitsTheSameFieldsOutsideTheDeclaredSection()
    {
        var manifest = SeedFromJsonBody(
            """
            { "slug": "acme/widget", "pluginTypeId": "acme-widget", "version": "1.2.3",
              "displayName": "Acme Widget", "description": "Acme Widget description" }
            """);

        Assert.Equal(PinnedNoDeploymentManifest, WithoutDeclaration(manifest));
    }

    [Fact]
    public void JsonBodyWithExplicitNullDeployment_EmitsTheSameFieldsOutsideTheDeclaredSection()
    {
        var manifest = SeedFromJsonBody(
            """
            { "slug": "acme/widget", "pluginTypeId": "acme-widget", "version": "1.2.3",
              "displayName": "Acme Widget", "description": "Acme Widget description",
              "deployment": null }
            """);

        Assert.Equal(PinnedNoDeploymentManifest, WithoutDeclaration(manifest));
    }

    [Fact]
    public void ExplicitJsonNullElement_EmitsTheSameFieldsOutsideTheDeclaredSection()
    {
        using var doc = JsonDocument.Parse("null");

        var manifest = BuildSeedManifest(doc.RootElement);

        Assert.Equal(PinnedNoDeploymentManifest, WithoutDeclaration(manifest));
    }

    [Fact]
    public void SuppliedDeployment_IsEmittedAsAnObjectUnderTheTopLevelDeploymentKey()
    {
        using var fixture = JsonDocument.Parse(DeploymentFixtureJson);

        var manifest = BuildSeedManifest(fixture.RootElement);

        using var emitted = JsonDocument.Parse(manifest);
        Assert.True(emitted.RootElement.TryGetProperty("deployment", out var section));
        Assert.Equal(JsonValueKind.Object, section.ValueKind);
    }

    [Fact]
    public void SuppliedDeployment_SurvivesTheSeedRoundTripUnmodified()
    {
        using var fixture = JsonDocument.Parse(DeploymentFixtureJson);

        var manifest = BuildSeedManifest(fixture.RootElement);

        using var emitted = JsonDocument.Parse(manifest);
        var section = emitted.RootElement.GetProperty("deployment");

        Assert.Equal(
            JsonSerializer.Serialize(fixture.RootElement),
            JsonSerializer.Serialize(section));
    }

    [Fact]
    public void SuppliedDeployment_StillParsesUnderDeploymentManifestParserAfterTheRoundTrip()
    {
        using var fixture = JsonDocument.Parse(DeploymentFixtureJson);

        var standalone = DeploymentManifestParser.Parse(fixture.RootElement, HostValidators, out var standaloneErrors);
        Assert.NotNull(standalone);
        Assert.Empty(standaloneErrors);

        var manifest = BuildSeedManifest(fixture.RootElement);

        using var emitted = JsonDocument.Parse(manifest);
        var parsed = DeploymentManifestParser.Parse(
            emitted.RootElement.GetProperty("deployment"),
            HostValidators,
            out var errors);

        Assert.Empty(errors);
        Assert.NotNull(parsed);
    }

    [Fact]
    public void DeploymentPostedInTheJsonBody_ReachesTheEmittedManifestAndParses()
    {
        var manifest = SeedFromJsonBody(
            $$"""
            { "slug": "acme/widget", "pluginTypeId": "acme-widget", "version": "1.2.3",
              "displayName": "Acme Widget", "description": "Acme Widget description",
              "deployment": {{DeploymentFixtureJson}} }
            """);

        using var emitted = JsonDocument.Parse(manifest);
        var parsed = DeploymentManifestParser.Parse(
            emitted.RootElement.GetProperty("deployment"),
            HostValidators,
            out var errors);

        Assert.Empty(errors);
        Assert.NotNull(parsed);
        Assert.Equal("matter-adapter", Assert.Single(parsed!.Workloads).Id);
    }

    [Fact]
    public void ExistingOptionalGrammarIsUnaffectedByTheNewParameter()
    {
        var manifest = SeedFromJsonBody(
            """
            { "slug": "acme/widget", "pluginTypeId": "acme-widget", "version": "1.2.3",
              "displayName": "Acme Widget", "description": "Acme Widget description",
              "permissions": ["devices.read", "devices.write!"], "deviceTypes": ["light"] }
            """);

        using var emitted = JsonDocument.Parse(manifest);
        Assert.False(emitted.RootElement.TryGetProperty("deployment", out _));
        Assert.Equal(
            """[{"code":"devices.write","required":true}]""",
            JsonSerializer.Serialize(
                emitted.RootElement.GetProperty("permissions")
                    .EnumerateArray()
                    .Where(p => p.ValueKind == JsonValueKind.Object)
                    .ToArray()));
    }
}
