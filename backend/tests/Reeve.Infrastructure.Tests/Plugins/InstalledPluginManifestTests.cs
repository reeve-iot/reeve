using Reeve.PluginPackaging.Loading;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginManifestTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "InstalledPluginManifestTests_" + Guid.NewGuid().ToString("N"));

    public InstalledPluginManifestTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void WriteManifest(string directory, string json)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), json);
    }

    private const string ValidJson = """
        {
          "pluginTypeId": "acme-foo",
          "version": "1.2.3",
          "displayName": "Acme Foo",
          "dllAssetName": "AcmeFoo.dll",
          "minSdkVersion": "1.0.0",
          "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
        }
        """;

    [Fact]
    public void TryRead_returns_null_when_manifest_file_is_absent()
    {
        InstalledPluginManifest.TryRead(_dir).Should().BeNull();
    }

    [Fact]
    public void TryRead_parses_plugin_type_and_entry_dll()
    {
        WriteManifest(_dir, ValidJson);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.PluginTypeId.Should().Be("acme-foo");
        manifest.DllAssetName.Should().Be("AcmeFoo.dll");
        manifest.ResolveEntry(Reeve.Application.Versioning.HostRuntimeVersion.Current).Entry
            .Should().BeOfType<Reeve.Application.Versioning.PluginEntry.Resolved>()
            .Which.EntryPath.Should().Be(Path.Combine(_dir, "AcmeFoo.dll"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{ "pluginTypeId": "x" }""")]
    [InlineData("""{ "pluginTypeId": "", "dllAssetName": "A.dll" }""")]
    public void TryRead_returns_null_for_malformed_or_incomplete_manifest(string json)
    {
        WriteManifest(_dir, json);
        InstalledPluginManifest.TryRead(_dir).Should().BeNull();
    }

    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("sub/dir.dll")]
    [InlineData("evil.exe")]
    [InlineData("plain")]
    public void TryRead_rejects_dllAssetName_that_is_not_a_plain_dll_filename(string dllAssetName)
    {
        WriteManifest(_dir, $$"""{ "pluginTypeId": "acme-foo", "dllAssetName": "{{dllAssetName}}" }""");
        InstalledPluginManifest.TryRead(_dir).Should().BeNull();
    }

    [Fact]
    public void ScanInstallRoot_finds_nested_manifests_and_reports_corrupt_ones()
    {
        var goodDir = Path.Combine(_dir, "repo-a", "1.0.0");
        var badDir = Path.Combine(_dir, "repo-b", "2.0.0");
        WriteManifest(goodDir, ValidJson);
        WriteManifest(badDir, "{ not json");

        var invalid = new List<string>();
        var found = InstalledPluginManifest.ScanDirectory(_dir, invalid.Add);

        found.Should().ContainSingle(m => m.PluginTypeId == "acme-foo");
        invalid.Should().ContainSingle(p => p.StartsWith(badDir, StringComparison.Ordinal));
    }

    [Fact]
    public void ScanInstallRoot_returns_empty_for_missing_root()
    {
        InstalledPluginManifest.ScanDirectory(Path.Combine(_dir, "does-not-exist")).Should().BeEmpty();
    }

    [Fact]
    public void TryRead_trims_the_pluginTypeId()
    {
        WriteManifest(_dir, """
            {
              "pluginTypeId": "  acme-foo  ",
              "version": "1.2.3",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFoo.dll",
              "minSdkVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull("a padded install must still load, not be discarded");
        manifest!.PluginTypeId.Should().Be("acme-foo",
            "every id it is joined against — PluginInstance, PluginGrant — is stored trimmed");
    }

    [Fact]
    public void TryRead_preserves_the_case_of_the_pluginTypeId()
    {
        WriteManifest(_dir, """
            {
              "pluginTypeId": "Acme-Foo",
              "version": "1.2.3",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFoo.dll",
              "minSdkVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        InstalledPluginManifest.TryRead(_dir)!.PluginTypeId.Should().Be("Acme-Foo");
    }

    [Fact]
    public void TryRead_trims_requested_permission_codes()
    {
        WriteManifest(_dir, """
            {
              "pluginTypeId": "acme-foo",
              "version": "1.2.3",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFoo.dll",
              "minSdkVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
              "permissions": [" cache ", {"code": "\tnetwork.http", "required": true}]
            }
            """);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest!.Permissions.Codes.Should().BeEquivalentTo(new[] { "cache", "network.http" });
        manifest.Permissions.RequiredCodes.Should().BeEquivalentTo(new[] { "network.http" });
    }

    private const string DeploymentAndPermissions = """
          "permissions": ["http.outbound"],
          "hosts": ["example.org"],
          "deployment": {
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

    [Fact]
    public void An_installed_manifest_carries_its_declaration()
    {
        var assemblyPath = PoolFixtureAssemblies.PathOf("PluginForPool");
        var described = new Reeve.PluginPackaging.Loading.PluginTypeDescriber().Describe(assemblyPath, "pool-fixture-json");
        DeclaredManifests.Write(_dir, assemblyPath, "pool-fixture-json");

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.DeclaredProblem.Should().BeNull();
        manifest.Declared.Should().NotBeNull();
        Reeve.PluginPackaging.Declarations.PluginDeclarations
            .FirstDifference(Reeve.PluginPackaging.Declarations.PluginDeclarations.Of(described), manifest.Declared!)
            .Should().BeNull();
    }

    [Fact]
    public void An_installed_manifest_without_a_declaration_reads_as_before()
    {
        WriteManifest(_dir, ValidJson);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.Declared.Should().BeNull();
        manifest.DeclaredProblem.Should().BeNull();
    }

    [Fact]
    public void An_installed_manifest_with_an_unreadable_declaration_keeps_its_deployment_and_permissions_and_carries_the_problem()
    {
        WriteManifest(_dir, $$"""
            {
              "pluginTypeId": "acme-foo",
              "version": "1.2.3",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFoo.dll",
              "minSdkVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
              "declared": { "schemaVersion": 1 },
            {{DeploymentAndPermissions}}
            }
            """);

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.Declared.Should().BeNull();
        manifest.DeclaredProblem.Should().NotBeNullOrEmpty();
        manifest.Deployment.Should().NotBeNull();
        manifest.DeploymentErrors.Should().BeNull();
        manifest.Permissions.Codes.Should().Equal("http.outbound");
        manifest.Permissions.Hosts.Should().Equal("example.org");
    }

    [Fact]
    public void The_manifest_of_an_executable_names_it_and_resolves_to_the_build_of_the_host()
    {
        var host = Reeve.Application.Versioning.HostRuntimeVersion.Current;
        var package = new NativePackage { RuntimeIdentifiers = [host.RuntimeIdentifier!] }.Built();
        package.WriteTo(_dir);
        WriteManifest(_dir, package.Manifest());

        var manifest = InstalledPluginManifest.TryRead(_dir);

        manifest.Should().NotBeNull();
        manifest!.Executable.Should().Be(NativePackage.Executable);
        manifest.DllAssetName.Should().BeNullOrEmpty();
        manifest.Declared.Should().NotBeNull();
        manifest.ResolveEntry(host).Entry.Should().BeOfType<Reeve.Application.Versioning.PluginEntry.Resolved>()
            .Which.EntryPath.Should().Be(Path.Combine(_dir, host.RuntimeIdentifier!, NativePackage.Executable));
    }
}
