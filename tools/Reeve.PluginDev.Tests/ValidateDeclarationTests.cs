using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginDev.TestSupport;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;

namespace Reeve.PluginDev.Tests;

public sealed class ValidateDeclarationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Reeve PluginDev Validate " + Guid.NewGuid().ToString("N"));

    public ValidateDeclarationTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Validate_accepts_a_manifest_that_declares_what_the_code_declares()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(0, stdout);
        stdout.Should().Contain("\"status\":\"ok\"");
    }

    [Fact]
    public async Task Validate_rejects_a_declaration_that_differs_from_the_code()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);
        var node = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        var factory = node["declared"]!["factory"]!.AsObject();
        var original = factory["displayName"]!.GetValue<string>();
        factory["displayName"] = "Edited by hand";
        File.WriteAllText(manifest, node.ToJsonString());

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(3);
        stdout.Should().Contain("declaration_mismatch").And.Contain("factory.displayName")
            .And.NotContain(original).And.NotContain("Edited by hand");
    }

    [Fact]
    public async Task Validate_rejects_a_declaration_it_cannot_read()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);
        var node = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        node["declared"]!["schemaVersion"] = 0;
        File.WriteAllText(manifest, node.ToJsonString());

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(3);
        stdout.Should().Contain("invalid_declaration");
    }

    [Fact]
    public async Task Validate_with_metadata_only_rejects_a_declaration_it_cannot_read()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);
        var node = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        node["declared"]!["schemaVersion"] = 0;
        File.WriteAllText(manifest, node.ToJsonString());

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithObserver", "--metadata-only");

        exitCode.Should().Be(3);
        stdout.Should().Contain("invalid_declaration");
    }

    [Fact]
    public async Task Validate_rejects_a_declaration_the_install_reader_refuses_with_the_readers_reason()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);
        var node = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        node["declared"]!["factory"]!["displayName"] = "";
        File.WriteAllText(manifest, node.ToJsonString());

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(3);
        stdout.Should().Contain("invalid_declaration").And.Contain("DisplayName must not be empty.");
    }

    [Fact]
    public async Task A_built_native_manifest_without_a_declaration_is_refused_as_declaration_missing()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture", built: true);

        var (exitCode, stdout, stderr) = await ValidateWithErrorAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(3, stdout);
        stdout.Should().Contain("\"Code\":\"declaration_missing\"");
        stderr.Should().NotContain("no declared section");
    }

    [Fact]
    public async Task A_builds_manifest_without_a_declaration_is_refused_as_declaration_missing()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture", built: true, builds: true);

        var (exitCode, stdout, _) = await ValidateWithErrorAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(3, stdout);
        stdout.Should().Contain("\"Code\":\"declaration_missing\"");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_manifest_without_a_declaration_passes_and_says_what_adds_it(bool metadataOnly)
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");

        var (exitCode, stdout, stderr) = await ValidateWithErrorAsync(manifest, "PluginWithObserver", metadataOnly ? ["--metadata-only"] : []);

        exitCode.Should().Be(0, stdout);
        stdout.Should().Contain("\"status\":\"ok\"");
        stderr.Should().Contain("no declared section").And.Contain("pack");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_manifest_with_a_declaration_is_judged_like_any_other_and_says_nothing_of_a_missing_section(bool metadataOnly)
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);

        var (exitCode, stdout, stderr) = await ValidateWithErrorAsync(manifest, "PluginWithObserver", metadataOnly ? ["--metadata-only"] : []);

        exitCode.Should().Be(0, stdout);
        stdout.Should().Contain("\"status\":\"ok\"");
        stderr.Should().NotContain("no declared section");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_declaration_the_install_refuses_is_refused_with_the_installs_code(bool metadataOnly)
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);
        var node = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        node["declared"]!["factory"]!["displayName"] = "";
        File.WriteAllText(manifest, node.ToJsonString());

        var (exitCode, stdout, _) = await ValidateWithErrorAsync(manifest, "PluginWithObserver", metadataOnly ? ["--metadata-only"] : []);

        exitCode.Should().Be(3, stdout);
        stdout.Should().Contain("\"Code\":\"invalid_declaration\"").And.NotContain("declaration_invalid");
    }

    [Fact]
    public async Task A_source_manifest_with_a_declaration_the_install_refuses_is_refused()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        await DeclareAsync(manifest);
        var node = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        node["declared"]!["schemaVersion"] = 0;
        File.WriteAllText(manifest, node.ToJsonString());

        var (exitCode, stdout, _) = await ValidateWithErrorAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(3);
        stdout.Should().Contain("\"Code\":\"invalid_declaration\"");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validate_rejects_a_manifest_over_the_size_cap_before_it_parses_it(bool metadataOnly)
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");
        var node = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        node["padding"] = new string('x', (int)Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes);
        File.WriteAllText(manifest, node.ToJsonString());

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithObserver", metadataOnly ? ["--metadata-only"] : []);

        exitCode.Should().Be(3);
        stdout.Should().Contain("\"Code\":\"manifest_too_large\"");
    }

    [Fact]
    public async Task Validate_describes_the_code_of_a_manifest_without_a_declaration()
    {
        var manifest = Stage("PluginWithObserver", "observer-fixture");

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithObserver");

        exitCode.Should().Be(0, stdout);
        JsonNode.Parse(File.ReadAllText(manifest))!.AsObject().ContainsKey(PluginDeclarationSchema.Member).Should().BeFalse();
    }

    [Fact]
    public async Task Validate_rejects_code_that_cannot_be_described()
    {
        var manifest = Stage("PluginWithThrowingFactory", "throwing");

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithThrowingFactory");

        exitCode.Should().Be(3);
        stdout.Should().Contain("declaration_failed");
    }

    [Fact]
    public async Task Validate_with_metadata_only_runs_no_plugin_code()
    {
        var manifest = Stage("PluginWithThrowingFactory", "throwing");

        var (exitCode, stdout) = await ValidateAsync(manifest, "PluginWithThrowingFactory", "--metadata-only");

        stdout.Should().NotContain("declaration_failed");
        exitCode.Should().Be(0, stdout);
    }

    private string Stage(string fixture, string pluginTypeId, bool built = false, bool builds = false)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(FixtureBuilds.Directory(fixture), fixture + ".dll"))));
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = pluginTypeId,
            ["displayName"] = "Fixture",
            ["version"] = "1.0.0",
            ["dllAssetName"] = fixture + ".dll",
            ["sha256"] = built ? hash : "REPLACED_BY_CI",
            ["minBackendVersion"] = "1.0.0",
        };
        if (builds)
        {
            manifest.Remove("sha256");
            manifest.Remove("minBackendVersion");
            manifest["builds"] = new JsonArray(new JsonObject
            {
                ["targetFramework"] = TestBuildOutput.FixtureTargetFramework,
                ["sha256"] = hash,
                ["minBackendVersion"] = "1.0.0",
            });
        }
        var path = Path.Combine(root, "reeve-plugin.json");
        File.WriteAllText(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        foreach (var file in Directory.EnumerateFiles(FixtureBuilds.Directory(fixture)))
        {
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        }

        return path;
    }

    private static async Task DeclareAsync(string manifest)
    {
        var previous = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            (await DeclareCommand.RunAsync(["--manifest", manifest], NullLogger.Instance)).Should().Be(0, captured.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    private async Task<(int ExitCode, string Stdout)> ValidateAsync(string manifest, string fixture, params string[] extra)
    {
        var (exitCode, stdout, _) = await ValidateWithErrorAsync(manifest, fixture, extra);
        return (exitCode, stdout);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> ValidateWithErrorAsync(string manifest, string fixture, params string[] extra)
    {
        string[] args = ["--manifest", manifest, "--dll", Path.Combine(root, fixture + ".dll"), "--sdk-version", "1.0.0", .. extra];
        using var loggerFactory = new NullLoggerFactory();
        var captured = new StringWriter();
        var capturedError = new StringWriter();
        var previous = Console.Out;
        var previousError = Console.Error;
        Console.SetOut(captured);
        Console.SetError(capturedError);
        try
        {
            var exitCode = await ValidateCommand.RunAsync(args, NullLogger.Instance, loggerFactory);
            return (exitCode, captured.ToString(), capturedError.ToString());
        }
        finally
        {
            Console.SetOut(previous);
            Console.SetError(previousError);
        }
    }
}
