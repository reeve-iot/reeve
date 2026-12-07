using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginDev;
using Reeve.PluginPackaging.Declarations;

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

    private const string InputOnlyFactory = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Reeve.PluginAbstractions;

        namespace Acme.Parts;

        public sealed class Factory : IPluginFactory
        {
            public string PluginTypeId => "acme-parts";
            public string DisplayName => "Acme Parts";
            public string Description => "Acme Parts";
            public PluginCategory Category => PluginCategory.Input;
            public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new PluginConfigField[0];

            public InputPlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => new InputPlugin();

            IReevePlugin IPluginFactory.Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => new InputPlugin();
        }

        public sealed class InputPlugin : IReevePlugin, IInputPlugin
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public PluginHealthReport GetHealth() => new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
            public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) => Task.CompletedTask;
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
    public async Task Validate_metadata_only_refuses_a_capability_the_code_does_not_implement()
    {
        var (exitCode, stdout) = await ValidateAsync(InputOnlyFactory, Manifest("output"), "--metadata-only");

        exitCode.Should().Be(3, stdout);
        stdout.Should().Contain("\"Code\":\"preflight_capability_mismatch\"");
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
    public async Task An_assembly_with_no_factory_that_exports_a_part_registration_passes_the_preflight()
    {
        var dllPath = Emit(BlockOnly);
        var validator = new Reeve.PluginDev.Preflight.PluginPreflightValidator(
            NullLogger<Reeve.PluginDev.Preflight.PluginPreflightValidator>.Instance,
            Environment.Version.Major);

        var result = await validator.ValidateAsync(
            dllPath, new Reeve.PluginDev.Preflight.PreflightManifest("acme-parts", ["block"], null), "1.0.0", CancellationToken.None);

        result.Should().BeOfType<Reeve.PluginDev.Preflight.PreflightValidationResult.Success>();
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

    [Theory]
    [InlineData("10.0.0.1", 3)]
    [InlineData("not a host", 3)]
    [InlineData("config:Broker:sideways", 3)]
    [InlineData("api.acme.com", 0)]
    [InlineData("config:Broker:url", 0)]
    public async Task A_hosts_entry_the_install_refuses_is_refused_by_validate_and_a_valid_one_passes(string host, int expectedExit)
    {
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, $$"""
            {
              "pluginTypeId": "acme-parts",
              "displayName": "Acme Parts",
              "version": "0.1.0",
              "dllAssetName": "Acme.Parts.dll",
              "sha256": "REPLACED_BY_CI",
              "capabilities": [ "block" ],
              "permissions": [ "http.outbound" ],
              "hosts": [ "{{host}}" ]
            }
            """, "--metadata-only");

        exitCode.Should().Be(expectedExit, stdout);
        if (expectedExit != 0) stdout.Should().Contain("invalid_manifest");
    }

    [Theory]
    [InlineData("\"not-a-deployment\"")]
    [InlineData("{ \"workloads\": \"nonsense\" }")]
    public async Task A_deployment_section_the_install_refuses_is_refused_by_validate_with_the_same_reason(string deployment)
    {
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, $$"""
            {
              "pluginTypeId": "acme-parts",
              "displayName": "Acme Parts",
              "version": "0.1.0",
              "dllAssetName": "Acme.Parts.dll",
              "sha256": "REPLACED_BY_CI",
              "capabilities": [ "block" ],
              "permissions": [],
              "deployment": {{deployment}}
            }
            """, "--metadata-only");

        exitCode.Should().Be(3, stdout);
        stdout.Should().Contain("invalid_manifest").And.Contain("section is invalid");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"manifest\"")]
    public async Task A_manifest_that_is_not_a_json_object_is_an_invalid_manifest(string manifest)
    {
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, manifest, "--metadata-only");

        exitCode.Should().Be(3, stdout);
        stdout.Should().Contain("invalid_manifest");
    }

    [Fact]
    public async Task A_valid_deployment_section_is_accepted_by_validate()
    {
        var bluetooth = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "deployment-bluetooth.json"));

        var (exitCode, stdout) = await ValidateAsync(BlockOnly, $$"""
            {
              "pluginTypeId": "acme-parts",
              "displayName": "Acme Parts",
              "version": "0.1.0",
              "dllAssetName": "Acme.Parts.dll",
              "sha256": "REPLACED_BY_CI",
              "capabilities": [ "block" ],
              "permissions": [],
              "deployment": {{bluetooth}}
            }
            """, "--metadata-only");

        exitCode.Should().Be(0, stdout);
    }

    [Fact]
    public async Task The_renamed_host_version_flag_is_refused()
    {
        var (exitCode, _) = await ValidateAsync(BlockOnly, Manifest("block"), "--metadata-only", "--host-version", "1.0.0");

        exitCode.Should().Be(2);
    }

    [Theory]
    [InlineData("2.0.0", 3)]
    [InlineData("1.0.0", 0)]
    public async Task A_wasm_abi_the_install_refuses_is_refused_by_validate_and_the_current_one_passes(string abi, int expectedExit)
    {
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, $$"""
            {
              "pluginTypeId": "acme-parts",
              "displayName": "Acme Parts",
              "version": "0.1.0",
              "loader": "wasm",
              "moduleAssetName": "m.wasm",
              "abiVersion": "{{abi}}",
              "sha256": "REPLACED_BY_CI",
              "capabilities": [ "block" ],
              "permissions": []
            }
            """, "--metadata-only");

        exitCode.Should().Be(expectedExit, stdout);
        if (expectedExit != 0) stdout.Should().Contain("unsupported_abi");
    }

    [Theory]
    [InlineData("api.acme.com", 3)]
    [InlineData("", 0)]
    public async Task A_declared_factory_that_breaks_a_factory_rule_is_refused_by_validate(string requestedHost, int expectedExit)
    {
        var requested = requestedHost.Length == 0 ? [] : new[] { requestedHost };
        var factory = new PluginFactoryDescriptor("Acme", "Acme", PluginCategory.Input, [], [], [], [], requested, false);
        var declaration = new PluginDeclaration(PluginDeclarationSchema.Current, factory, new PluginPartsDescriptor([], [], []));
        var (exitCode, stdout) = await ValidateAsync(BlockOnly, $$"""
            {
              "pluginTypeId": "acme-parts",
              "displayName": "Acme Parts",
              "version": "0.1.0",
              "dllAssetName": "Acme.Parts.dll",
              "sha256": "REPLACED_BY_CI",
              "capabilities": [ "block" ],
              "permissions": [],
              "{{PluginDeclarationSchema.Member}}": {{PluginDeclarations.ToNode(declaration)!.ToJsonString()}}
            }
            """, "--metadata-only");

        exitCode.Should().Be(expectedExit, stdout);
        if (expectedExit != 0) stdout.Should().Contain("invalid_declaration");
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

    private async Task<(int ExitCode, string Stdout)> ValidateAsync(string source, string manifest, params string[] extra)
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
                ["--manifest", manifestPath, "--dll", dllPath, "--sdk-version", "1.0.0", .. extra], NullLogger.Instance, loggerFactory);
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
