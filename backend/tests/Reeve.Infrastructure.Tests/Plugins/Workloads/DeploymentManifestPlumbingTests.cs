using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class DeploymentManifestPlumbingTests : IDisposable
{
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";

    private static readonly string ManifestWithDeployment = $$"""
    {
      "pluginTypeId": "my-plugin",
      "version": "1.0.0",
      "displayName": "My Plugin",
      "dllAssetName": "MyPlugin.dll",
      "sha256": "{{Sha256}}",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "adapter",
            "displayName": "Adapter",
            "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "single-node",
            "privileges": { "capabilities": ["NET_ADMIN"], "runAsRoot": true },
            "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ],
            "health": { "mode": "adapter-session" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private static readonly string ManifestWithoutDeployment = $$"""
    {
      "pluginTypeId": "my-plugin",
      "version": "1.0.0",
      "displayName": "My Plugin",
      "dllAssetName": "MyPlugin.dll",
      "sha256": "{{Sha256}}"
    }
    """;

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "DeploymentPlumbingTests_" + Guid.NewGuid().ToString("N"));

    public DeploymentManifestPlumbingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void ParseManifest_carries_the_deployment_section_into_ManifestDocument()
    {
        var doc = PluginRepositoryService.ParseManifest(ManifestWithDeployment);

        doc.Deployment.Should().NotBeNull("the deployment key must be read, not silently dropped");
        doc.Deployment!.SchemaVersion.Should().Be(1);
        var wl = doc.Deployment.Workloads.Should().ContainSingle().Subject;
        wl.Id.Should().Be("adapter");
        wl.Kind.Should().Be(WorkloadKind.SingleNode);
        wl.Privileges!.Capabilities.Should().ContainSingle().Which.Should().Be(WorkloadCapability.NetAdmin);
        wl.Health.Mode.Should().Be(new WorkloadHealthMode("adapter-session"));
    }

    [Fact]
    public void ParseManifest_without_deployment_leaves_it_null_and_still_parses()
    {
        var doc = PluginRepositoryService.ParseManifest(ManifestWithoutDeployment);

        doc.Deployment.Should().BeNull();
        doc.PluginTypeId.Should().Be("my-plugin");
        doc.DllAssetName.Should().Be("MyPlugin.dll");
    }

    [Fact]
    public void ParseManifest_with_structurally_invalid_deployment_fails_closed()
    {
        var bad = $$"""
        {
          "pluginTypeId": "my-plugin",
          "version": "1.0.0",
          "displayName": "My Plugin",
          "dllAssetName": "MyPlugin.dll",
          "sha256": "{{Sha256}}",
          "deployment": { "schemaVersion": 2, "workloads": [] }
        }
        """;

        var act = () => PluginRepositoryService.ParseManifest(bad);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Message.Should().Contain("deployment");
    }

    [Fact]
    public void ParseManifest_carries_callsBackendRest_true_into_typed_privileges()
    {
        var json = $$"""
        {
          "pluginTypeId": "my-plugin",
          "version": "1.0.0",
          "displayName": "My Plugin",
          "dllAssetName": "MyPlugin.dll",
          "sha256": "{{Sha256}}",
          "deployment": {
            "schemaVersion": 1,
            "workloads": [
              {
                "id": "adapter",
                "displayName": "Adapter",
                "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
                "kind": "single-node",
                "privileges": { "callsBackendRest": true },
                "health": { "mode": "adapter-session" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """;

        var doc = PluginRepositoryService.ParseManifest(json);

        doc.Deployment.Should().NotBeNull();
        var wl = doc.Deployment!.Workloads.Should().ContainSingle().Subject;
        wl.Privileges!.CallsBackendRest.Should().BeTrue("the callsBackendRest key must be read, not dropped by the allowlist");
    }

    [Fact]
    public void ParseManifest_absent_callsBackendRest_defaults_false()
    {
        var doc = PluginRepositoryService.ParseManifest(ManifestWithDeployment);

        var wl = doc.Deployment!.Workloads.Should().ContainSingle().Subject;
        wl.Privileges!.CallsBackendRest.Should().BeFalse("an absent callsBackendRest defaults false (opt-in privilege)");
    }

    [Fact]
    public void ParseManifest_rejects_an_unknown_privileges_sibling_key()
    {
        var bad = $$"""
        {
          "pluginTypeId": "my-plugin",
          "version": "1.0.0",
          "displayName": "My Plugin",
          "dllAssetName": "MyPlugin.dll",
          "sha256": "{{Sha256}}",
          "deployment": {
            "schemaVersion": 1,
            "workloads": [
              {
                "id": "adapter",
                "displayName": "Adapter",
                "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
                "kind": "single-node",
                "privileges": { "callsBackendRest": true, "callsBackendRestX": true },
                "health": { "mode": "adapter-session" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """;

        var act = () => PluginRepositoryService.ParseManifest(bad);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Message.Should().Contain("deployment");
    }

    [Fact]
    public void ParseManifest_carries_hostPaths_into_typed_privileges()
    {
        var json = $$"""
        {
          "pluginTypeId": "my-plugin",
          "version": "1.0.0",
          "displayName": "My Plugin",
          "dllAssetName": "MyPlugin.dll",
          "sha256": "{{Sha256}}",
          "deployment": {
            "schemaVersion": 1,
            "workloads": [
              {
                "id": "discovery",
                "displayName": "Discovery",
                "image": { "ref": "registry.example.com/reeve/discovery", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
                "kind": "per-node",
                "privileges": { "hostPaths": [ { "parameter": "usbSys", "mountPath": "/host/sys/bus/usb", "description": "USB enumeration" } ] },
                "parameters": [ { "name": "usbSys", "type": "hostPath", "default": "/sys/bus/usb" } ],
                "health": { "mode": "container" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """;

        var doc = PluginRepositoryService.ParseManifest(json);

        doc.Deployment.Should().NotBeNull();
        var wl = doc.Deployment!.Workloads.Should().ContainSingle().Subject;
        var hp = wl.Privileges!.HostPaths.Should().ContainSingle().Subject;
        hp.Parameter.Should().Be("usbSys", "the hostPaths key must be read, not dropped by the allowlist");
        hp.MountPath.Should().Be("/host/sys/bus/usb");
        hp.Description.Should().Be("USB enumeration");
        wl.Parameters.Should().ContainSingle().Which.Type.Should().Be(WorkloadParameterType.HostPath);
    }

    [Fact]
    public void ParseManifest_absent_hostPaths_defaults_empty()
    {
        var doc = PluginRepositoryService.ParseManifest(ManifestWithDeployment);

        var wl = doc.Deployment!.Workloads.Should().ContainSingle().Subject;
        wl.Privileges!.HostPaths.Should().BeEmpty("an absent hostPaths defaults to empty");
    }

    [Fact]
    public void InstalledPluginManifest_TryRead_exposes_the_deployment_section()
    {
        File.WriteAllText(Path.Combine(_dir, InstalledPluginManifest.FileName), ManifestWithDeployment);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.Deployment.Should().NotBeNull("the on-disk load path must surface deployment for later tasks");
        manifest.Deployment!.Workloads.Should().ContainSingle().Which.Id.Should().Be("adapter");
    }

    [Fact]
    public void InstalledPluginManifest_TryRead_without_deployment_is_null_but_loads()
    {
        File.WriteAllText(Path.Combine(_dir, InstalledPluginManifest.FileName), ManifestWithoutDeployment);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.Deployment.Should().BeNull();
        manifest.PluginTypeId.Should().Be("my-plugin");
    }

    [Fact]
    public void InstalledPluginManifest_TryRead_tolerates_a_malformed_deployment_without_crashing()
    {
        var badDeployment = $$"""
        {
          "pluginTypeId": "my-plugin",
          "version": "1.0.0",
          "displayName": "My Plugin",
          "dllAssetName": "MyPlugin.dll",
          "sha256": "{{Sha256}}",
          "deployment": { "schemaVersion": 99, "workloads": "not-an-array" }
        }
        """;
        File.WriteAllText(Path.Combine(_dir, InstalledPluginManifest.FileName), badDeployment);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.PluginTypeId.Should().Be("my-plugin");
        manifest.Deployment.Should().BeNull();
    }

    [Fact]
    public void Marketplace_ParsedManifest_flags_HasDeployment_true_when_workloads_present()
    {
        var parsed = PluginMarketplaceService.TryParseManifest(ManifestWithDeployment);

        parsed.Should().NotBeNull();
        parsed!.HasDeployment.Should().BeTrue();
    }

    [Fact]
    public void Marketplace_ParsedManifest_flags_HasDeployment_false_without_deployment()
    {
        var parsed = PluginMarketplaceService.TryParseManifest(ManifestWithoutDeployment);

        parsed.Should().NotBeNull();
        parsed!.HasDeployment.Should().BeFalse();
    }
    private static string ManifestWithParameterDefault(string defaultValue, string type = "password") => $$"""
    {
      "pluginTypeId": "my-plugin",
      "version": "1.0.0",
      "displayName": "My Plugin",
      "dllAssetName": "MyPlugin.dll",
      "sha256": "{{Sha256}}",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "adapter",
            "displayName": "Adapter",
            "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "single-node",
            "parameters": [ { "name": "token", "displayName": "Token", "type": "{{type}}", "default": "{{defaultValue}}" } ],
            "env": [ { "name": "TOKEN", "from": "parameter:token" } ],
            "health": { "mode": "adapter-session" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    [Theory]
    [InlineData("ref:home:reeve/authentication#jwt-signing-key")]
    [InlineData("enc:v1:AAAA")]
    public void ParseManifest_refuses_a_password_default_that_names_a_secret(string secretDefault)
    {
        // Reeve.Workloads refuses a password default like this itself, before the host's own check runs.
        var act = () => PluginRepositoryService.ParseManifest(ManifestWithParameterDefault(secretDefault));

        act.Should().Throw<PluginInstallFailedException>()
            .Where(ex => ex.Reason == "invalid_manifest" && ex.Message.Contains("'token'"),
                "only the operator names a secret; a publisher's default would pick one from the operator's provider");
    }

    [Theory]
    [InlineData("ref:home:reeve/authentication#jwt-signing-key")]
    [InlineData("enc:v1:AAAA")]
    public void ParseManifest_refuses_a_parameter_default_that_names_a_secret_whatever_its_type(string secretDefault)
    {
        // The library judges only password parameters; the host refuses a secret default on any type.
        var act = () => PluginRepositoryService.ParseManifest(ManifestWithParameterDefault(secretDefault, type: "text"));

        act.Should().Throw<PluginInstallFailedException>()
            .Where(ex => ex.Reason == "invalid_manifest" && ex.Message.Contains("adapter.token"),
                "only the operator names a secret; a publisher's default would pick one from the operator's provider");
    }

    [Fact]
    public void ParseManifest_keeps_a_parameter_default_that_is_a_plain_value()
    {
        var doc = PluginRepositoryService.ParseManifest(ManifestWithParameterDefault("change-me"));

        doc.Deployment!.Workloads.Single().Parameters.Single().Default.Should().Be("change-me");
    }
}
