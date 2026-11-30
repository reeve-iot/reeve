using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginDev;

namespace Reeve.PluginDev.Tests;

public sealed class ValidateManifestAndPartKindsTests : IDisposable
{
    private const string BlockOnly = """
        using System.Collections.Generic;
        using ReeveWorkflow.Abstractions;

        namespace Acme.Parts;

        public sealed class Registration : IWorkflowBlockRegistration
        {
            public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => new IWorkflowBlockFactory[0];
        }
        """;

    private const string TriggerOnly = """
        using System.Collections.Generic;
        using Reeve.PluginAbstractions;

        namespace Acme.Parts;

        public sealed class Registration : ITriggerPluginRegistration
        {
            public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => new ITriggerPluginFactory[0];
        }
        """;

    private const string NoParts = """
        namespace Acme.Parts;

        public sealed class Nothing
        {
        }
        """;

    private readonly string dir =
        Path.Combine(Path.GetTempPath(), "ValidateManifestAndPartKindsTests_" + Guid.NewGuid().ToString("N"));

    public ValidateManifestAndPartKindsTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(BlockOnly, "block")]
    [InlineData(TriggerOnly, "trigger")]
    public async Task An_assembly_that_contributes_only_blocks_or_triggers_passes(string source, string capability)
    {
        var (exitCode, stdout) = await ValidateAsync(source, Manifest(capability));

        exitCode.Should().Be(0, stdout);
        stdout.Should().Contain("\"status\":\"ok\"");
    }

    [Fact]
    public async Task An_assembly_that_contributes_only_blocks_is_still_held_to_its_backend_floor()
    {
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, Manifest("block", minBackendVersion: "999.0.0"));

        exitCode.Should().Be(3);
        stdout.Should().Contain("preflight_min_backend_version_fail");
    }

    [Fact]
    public async Task An_assembly_that_contributes_no_plugin_part_is_refused_as_missing_a_factory()
    {
        var (exitCode, stdout) = await ValidateAsync(NoParts, Manifest("input"));

        exitCode.Should().Be(3);
        stdout.Should().Contain("preflight_factory_missing");
    }

    [Theory]
    [InlineData("""
        "displayName": "Acme Parts",
        "permissions": [ "devices.nonsense" ]
        """)]
    [InlineData("""
        "permissions": []
        """)]
    public async Task A_manifest_the_installer_would_refuse_is_refused(string tail)
    {
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, $$"""
            {
              "pluginTypeId": "acme-parts",
              "version": "0.1.0",
              "dllAssetName": "Acme.Parts.dll",
              "sha256": "REPLACED_BY_CI",
              "capabilities": [ "block" ],
              {{tail}}
            }
            """);

        exitCode.Should().Be(3);
        stdout.Should().Contain("invalid_manifest");
    }

    [Fact]
    public async Task The_host_reload_still_refuses_an_assembly_with_no_factory()
    {
        var dllPath = Emit(BlockOnly);
        var validator = new Reeve.Infrastructure.Plugins.Validation.PluginPreflightValidator(
            NullLogger<Reeve.Infrastructure.Plugins.Validation.PluginPreflightValidator>.Instance,
            Reeve.Application.Versioning.HostRuntimeVersion.Current);

        var forReload = await validator.ValidateAsync(
            dllPath, new Reeve.Application.Plugins.Validation.PreflightManifest("acme-parts", ["block"], null), "1.0.0", CancellationToken.None);
        var forTool = await validator.ValidateAsync(
            dllPath, new Reeve.Application.Plugins.Validation.PreflightManifest("acme-parts", ["block"], null) { AcceptsBootOnlyParts = true },
            "1.0.0", CancellationToken.None);

        forReload.Should().BeOfType<Reeve.Application.Plugins.Validation.PreflightValidationResult.Failure>()
            .Which.Reason.Code.Should().Be(Reeve.Application.Plugins.Validation.PreflightValidationFailure.Codes.FactoryMissing);
        forTool.Should().BeOfType<Reeve.Application.Plugins.Validation.PreflightValidationResult.Success>();
    }

    [Theory]
    [InlineData("""
        "sha256": "not-a-hash",
        """, "invalid_sha256")]
    [InlineData("", "invalid_manifest")]
    public async Task Only_the_source_placeholder_hash_is_replaced_before_the_install_parser(string sha256, string reason)
    {
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, $$"""
            {
              "pluginTypeId": "acme-parts",
              "displayName": "Acme Parts",
              "version": "0.1.0",
              "dllAssetName": "Acme.Parts.dll",
              {{sha256}}
              "capabilities": [ "block" ],
              "permissions": []
            }
            """);

        exitCode.Should().Be(3, stdout);
        stdout.Should().Contain(reason).And.Contain("sha256");
    }

    private static string Manifest(string capability, string minBackendVersion = "1.0.0") => $$"""
        {
          "pluginTypeId": "acme-parts",
          "displayName": "Acme Parts",
          "version": "0.1.0",
          "dllAssetName": "Acme.Parts.dll",
          "sha256": "REPLACED_BY_CI",
          "capabilities": [ "{{capability}}" ],
          "minBackendVersion": "{{minBackendVersion}}",
          "permissions": []
        }
        """;

    private async Task<(int ExitCode, string Stdout)> ValidateAsync(string source, string manifest)
    {
        var dllPath = Emit(source);
        var manifestPath = Path.Combine(dir, "reeve-plugin.json");
        await File.WriteAllTextAsync(manifestPath, manifest);

        using var loggerFactory = new NullLoggerFactory();
        var captured = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(captured);
        try
        {
            var exitCode = await ValidateCommand.RunAsync(
                ["--manifest", manifestPath, "--dll", dllPath, "--host-version", "1.0.0"], NullLogger.Instance, loggerFactory);
            return (exitCode, captured.ToString());
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    private string Emit(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            "Acme.Parts",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var outputDir = Path.Combine(dir, "bin");
        Directory.CreateDirectory(outputDir);
        var dllPath = Path.Combine(outputDir, "Acme.Parts.dll");
        var emitted = compilation.Emit(dllPath);
        emitted.Success.Should().BeTrue(string.Join('\n', emitted.Diagnostics));
        return dllPath;
    }
}
