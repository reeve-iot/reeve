using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Plugins.Validation;
using Reeve.Infrastructure.Plugins.Validation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Validation;

public sealed class PluginPreflightValidatorTests
{
    private static readonly string BaseDir = AppContext.BaseDirectory;
    private static readonly string BuildConfig =
        BaseDir.Contains("Debug", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
    private static readonly string FixturesRoot =
        Path.GetFullPath(Path.Combine(BaseDir, "..", "..", "..", "..", "Fixtures"));

    private static string FixtureDllPath =>
        Path.GetFullPath(Path.Combine(
            FixturesRoot, "PluginForPreflight", "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework,
            "Reeve.Plugins.PreflightFixture.dll"));

    private static string WorkflowBlockFixtureDllPath =>
        Path.GetFullPath(Path.Combine(
            FixturesRoot, "PluginWithWorkflowBlock", "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework,
            "Reeve.Plugins.WorkflowBlockFixture.dll"));

    private static string NewerSdkFixtureDir =>
        Path.GetFullPath(Path.Combine(FixturesRoot, "PluginWithNewerSharedSdk", "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework));

    private static string RemovedHostTypeFixtureDll =>
        Path.GetFullPath(Path.Combine(FixturesRoot, "PluginWithRemovedHostType", "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework,
            "Reeve.Plugins.RemovedHostTypeFixture.dll"));

    private readonly PluginPreflightValidator sut =
        new(NullLogger<PluginPreflightValidator>.Instance, hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private static string HostVersion => "0.2.0";

    [Fact]
    public async Task Manifest_requiring_a_newer_backend_is_refused()
    {
        RequireFixture();

        var manifest = new PreflightManifest(
            PluginTypeId: "preflight-fixture-input",
            Capabilities: ["input"],
            MinBackendVersion: "99.0.0");

        var result = await sut.ValidateAsync(FixtureDllPath, manifest, HostVersion, CancellationToken.None);

        var failure = result.Should().BeOfType<PreflightValidationResult.Failure>(
            "the install must be refused before the plugin ever runs").Subject;
        failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.MinBackendVersionFail);
        failure.Reason.Details.Should().ContainSingle()
            .Which.Should().Contain("99.0.0").And.Contain(HostVersion,
                "the message has to name both versions or the operator cannot act on it");
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("1.x")]
    public async Task Manifest_floor_that_is_not_a_version_is_refused(string floor)
    {
        RequireFixture();

        var manifest = new PreflightManifest(
            PluginTypeId: "preflight-fixture-input",
            Capabilities: ["input"],
            MinBackendVersion: floor);

        var result = await sut.ValidateAsync(FixtureDllPath, manifest, HostVersion, CancellationToken.None);

        var failure = result.Should().BeOfType<PreflightValidationResult.Failure>(
            "a floor the host cannot compare must not install as if there were none").Subject;
        failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.MinBackendVersionFail);
        failure.Reason.Details.Should().ContainSingle().Which.Should().Contain(floor);
    }

    [Fact]
    public async Task Manifest_requiring_an_older_backend_passes()
    {
        RequireFixture();

        var manifest = new PreflightManifest(
            PluginTypeId: "preflight-fixture-input",
            Capabilities: ["input"],
            MinBackendVersion: "0.0.1");

        var result = await sut.ValidateAsync(FixtureDllPath, manifest, HostVersion, CancellationToken.None);

        result.Should().BeOfType<PreflightValidationResult.Success>(
            "a satisfied floor must not become a refusal — a gate that says no to everything is not a gate");
    }

    [Fact]
    public async Task ValidDll_with_matching_manifest_passes()
    {
        RequireFixture();

        var manifest = new PreflightManifest(
            PluginTypeId: "preflight-fixture-input",
            Capabilities: ["input"],
            MinBackendVersion: null);

        var result = await sut.ValidateAsync(FixtureDllPath, manifest, HostVersion, CancellationToken.None);

        result.Should().BeOfType<PreflightValidationResult.Success>(
            "the valid fixture DLL should pass all checks");
    }

    [Fact]
    public async Task ValidDll_without_bundled_host_sdk_still_resolves_factory()
    {
        RequireFixture();

        var strippedDir = Path.Combine(Path.GetTempPath(), $"pma4-nosdk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(strippedDir);
        try
        {
            var strippedDll = Path.Combine(strippedDir, Path.GetFileName(FixtureDllPath));
            File.Copy(FixtureDllPath, strippedDll);

            File.Exists(Path.Combine(strippedDir, "Reeve.PluginAbstractions.dll"))
                .Should().BeFalse("the stripped candidate dir must not bundle the host SDK");
            File.Exists(Path.Combine(strippedDir, "Reeve.Contracts.dll"))
                .Should().BeFalse("the stripped candidate dir must not bundle the host SDK");

            var manifest = new PreflightManifest(
                PluginTypeId: "preflight-fixture-input",
                Capabilities: ["input"],
                MinBackendVersion: null);

            var result = await sut.ValidateAsync(strippedDll, manifest, HostVersion, CancellationToken.None);

            if (result is PreflightValidationResult.Failure failure)
            {
                failure.Reason.Code.Should().NotBe(
                    PreflightValidationFailure.Codes.FactoryMissing,
                    "a plugin that references but does not bundle the host SDK must still resolve its "
                    + "IPluginFactory via the host's plugin-SDK assemblies");
            }

            result.Should().BeOfType<PreflightValidationResult.Success>(
                "a well-formed plugin that does not bundle the host SDK must pass preflight");
        }
        finally
        {
            try { Directory.Delete(strippedDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Plugin_contributing_a_workflow_block_without_bundling_the_workflow_sdk_passes()
    {
        Assert.True(File.Exists(WorkflowBlockFixtureDllPath),
            $"Fixture DLL not found at {WorkflowBlockFixtureDllPath}. Build the PluginWithWorkflowBlock fixture project first.");

        var strippedDir = Path.Combine(Path.GetTempPath(), $"preflight-nosdk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(strippedDir);
        try
        {
            var strippedDll = Path.Combine(strippedDir, Path.GetFileName(WorkflowBlockFixtureDllPath));
            File.Copy(WorkflowBlockFixtureDllPath, strippedDll);

            File.Exists(Path.Combine(strippedDir, "ReeveWorkflow.Abstractions.dll"))
                .Should().BeFalse("the stripped candidate dir must not bundle the workflow SDK");
            File.Exists(Path.Combine(strippedDir, "Microsoft.Extensions.Logging.Abstractions.dll"))
                .Should().BeFalse("the stripped candidate dir must not bundle the logging abstractions");

            var manifest = new PreflightManifest(
                PluginTypeId: "workflow-block-fixture",
                Capabilities: [],
                MinBackendVersion: null);

            var result = await sut.ValidateAsync(strippedDll, manifest, HostVersion, CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Success>(
                "a plugin may leave every assembly the host shares with plugins out of its own folder");
        }
        finally
        {
            try { Directory.Delete(strippedDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Plugin_bundling_its_own_copy_of_a_shared_assembly_still_passes()
    {
        Assert.True(File.Exists(WorkflowBlockFixtureDllPath),
            $"Fixture DLL not found at {WorkflowBlockFixtureDllPath}. Build the PluginWithWorkflowBlock fixture project first.");

        var dir = Path.Combine(Path.GetTempPath(), $"preflight-bundled-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dll = Path.Combine(dir, Path.GetFileName(WorkflowBlockFixtureDllPath));
            File.Copy(WorkflowBlockFixtureDllPath, dll);
            File.Copy(
                Path.Combine(NewerSdkFixtureDir, "ReeveWorkflow.Abstractions.dll"),
                Path.Combine(dir, "ReeveWorkflow.Abstractions.dll"));

            var manifest = new PreflightManifest(PluginTypeId: "workflow-block-fixture", Capabilities: [], MinBackendVersion: null);

            var result = await sut.ValidateAsync(dll, manifest, HostVersion, CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Success>(
                "the host's copy is the one bound, so a bundled stand-in for it is irrelevant");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plugin_referencing_a_shared_assembly_newer_than_the_hosts_is_refused(bool bundleTheNewerCopy)
    {
        var fixtureDll = Path.Combine(NewerSdkFixtureDir, "Reeve.Plugins.NewerSdkFixture.dll");
        Assert.True(File.Exists(fixtureDll), $"Fixture DLL not found at {fixtureDll}. Build the PluginWithNewerSharedSdk fixture project first.");

        var dir = Path.Combine(Path.GetTempPath(), $"preflight-newer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dll = Path.Combine(dir, Path.GetFileName(fixtureDll));
            File.Copy(fixtureDll, dll);
            if (bundleTheNewerCopy)
            {
                File.Copy(Path.Combine(NewerSdkFixtureDir, "ReeveWorkflow.Abstractions.dll"), Path.Combine(dir, "ReeveWorkflow.Abstractions.dll"));
            }

            var manifest = new PreflightManifest(PluginTypeId: "newer-sdk-fixture", Capabilities: [], MinBackendVersion: null);

            var result = await sut.ValidateAsync(dll, manifest, HostVersion, CancellationToken.None);

            var failure = result.Should().BeOfType<PreflightValidationResult.Failure>(
                "the host cannot bind a shared assembly newer than its own, bundled or not").Subject;
            failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.AssemblyMissing);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Plugin_using_a_host_shared_type_the_host_does_not_provide_is_refused_naming_the_type()
    {
        Assert.True(File.Exists(RemovedHostTypeFixtureDll),
            $"Fixture DLL not found at {RemovedHostTypeFixtureDll}. Build the PluginWithRemovedHostType fixture project first.");

        var dir = Path.Combine(Path.GetTempPath(), $"preflight-removed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dll = Path.Combine(dir, Path.GetFileName(RemovedHostTypeFixtureDll));
            File.Copy(RemovedHostTypeFixtureDll, dll);
            var manifest = new PreflightManifest(PluginTypeId: "removed-host-type-fixture", Capabilities: [], MinBackendVersion: null);

            var result = await sut.ValidateAsync(dll, manifest, HostVersion, CancellationToken.None);

            var failure = result.Should().BeOfType<PreflightValidationResult.Failure>(
                "a plugin built against a contract the host no longer has must be refused before it runs").Subject;
            failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.HostTypeMissing);
            failure.Reason.Details.Should().ContainSingle()
                .Which.Should().Contain("Reeve.PluginAbstractions.IRemovedFacade");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(typeof(IInputPlugin), "input")]
    [InlineData(typeof(IOutputPlugin), "output")]
    [InlineData(typeof(INotificationSink), "notification")]
    public void MapInterfaceToCapability_maps_each_capability_interface_by_its_real_full_name(Type capabilityInterface, string expectedCapability)
    {
        PluginPreflightValidator.MapInterfaceToCapability(capabilityInterface.FullName)
            .Should().Be(expectedCapability,
                "the capability-subset check resolves interfaces by FullName; the map must track the real type");
    }

    [Fact]
    public void MapInterfaceToCapability_returns_null_for_unmapped_interface()
    {
        PluginPreflightValidator.MapInterfaceToCapability("Reeve.PluginAbstractions.IReevePlugin")
            .Should().BeNull("only specific capability interfaces map to a capability string");
    }

    [Fact]
    public async Task Dll_without_factory_fails_with_factory_missing_code()
    {
        var noFactoryDllPath = Path.GetFullPath(Path.Combine(
            FixturesRoot, "PluginWithJson12", "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework, "PluginWithJson12.dll"));

        Assert.True(File.Exists(noFactoryDllPath),
            $"PluginWithJson12.dll not found at {noFactoryDllPath}; build with PluginWithJson12 fixture project.");

        var manifest = new PreflightManifest("any-type-id", [], null);
        var result = await sut.ValidateAsync(noFactoryDllPath, manifest, HostVersion, CancellationToken.None);

        result.Should().BeOfType<PreflightValidationResult.Failure>();
        var failure = (PreflightValidationResult.Failure)result;
        failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.FactoryMissing,
            "a DLL without any IPluginFactory must return preflight_factory_missing");
    }

    [Fact]
    public async Task MinBackendVersion_too_high_fails_with_version_fail_code()
    {
        RequireFixture();

        var tempDllPath = await BuildSingleFactoryValidDll();
        try
        {
            var manifest = new PreflightManifest(
                PluginTypeId: "single-valid-fixture",
                Capabilities: [],
                MinBackendVersion: "99.0.0");

            var result = await sut.ValidateAsync(tempDllPath, manifest, "0.2.0", CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Failure>();
            var failure = (PreflightValidationResult.Failure)result;
            failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.MinBackendVersionFail);
            failure.Reason.Details.Should().ContainMatch("*99.0.0*");
        }
        finally
        {
            TryDelete(tempDllPath);
        }
    }

    [Fact]
    public async Task Validator_does_not_execute_static_constructor()
    {
        var sentinelPath = Path.Combine(Path.GetTempPath(), $"pma4-sentinel-{Guid.NewGuid():N}.txt");

        var tempDllPath = await BuildDllWithSentinelStaticConstructor(sentinelPath);
        try
        {
            var manifest = new PreflightManifest("sentinel-plugin", [], null);
            var result = await sut.ValidateAsync(tempDllPath, manifest, HostVersion, CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Success>("the validator must reach the factory type, not bail out early");
            File.Exists(sentinelPath).Should().BeFalse(
                "MetadataLoadContext must NOT execute static constructors; the sentinel file must remain absent");
        }
        finally
        {
            TryDelete(tempDllPath);
            TryDelete(sentinelPath);
        }
    }

    [Theory]
    [InlineData(true, "expression")]
    [InlineData(true, "block")]
    [InlineData(true, "const")]
    [InlineData(false, "expression")]
    [InlineData(false, "block")]
    [InlineData(false, "const")]
    public async Task A_factory_literal_that_differs_from_the_manifest_id_is_refused(bool release, string shape)
    {
        var dll = EmitDllFromSource("MismatchPlugin", FactorySource(IdProperty(shape, "factory-declared-id")), release);
        try
        {
            var manifest = new PreflightManifest("manifest-declared-id", [], null);

            var result = await sut.ValidateAsync(dll, manifest, HostVersion, CancellationToken.None);

            var failure = result.Should().BeOfType<PreflightValidationResult.Failure>(
                "an artifact whose factory answers to a different id than the install record must not be installed").Subject;
            failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.TypeMismatch);
            failure.Reason.Details.Should().ContainSingle().Which
                .Should().Contain("factory-declared-id").And.Contain("manifest-declared-id");
        }
        finally
        {
            TryDelete(dll);
        }
    }

    [Theory]
    [InlineData(true, "expression")]
    [InlineData(true, "block")]
    [InlineData(true, "const")]
    [InlineData(false, "expression")]
    [InlineData(false, "block")]
    [InlineData(false, "const")]
    public async Task A_factory_literal_that_equals_the_manifest_id_passes(bool release, string shape)
    {
        var dll = EmitDllFromSource("MatchingPlugin", FactorySource(IdProperty(shape, "same-id")), release);
        try
        {
            var result = await sut.ValidateAsync(dll, new PreflightManifest("same-id", [], null), HostVersion, CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Success>("reading the literal must not turn a matching id into a refusal");
        }
        finally
        {
            TryDelete(dll);
        }
    }

    [Fact]
    public async Task A_factory_literal_that_differs_from_the_manifest_id_only_in_case_passes()
    {
        var dll = EmitDllFromSource("CasePlugin", FactorySource(IdProperty("expression", "Case-Id")), release: true);
        try
        {
            var result = await sut.ValidateAsync(dll, new PreflightManifest("case-id", [], null), HostVersion, CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Success>();
        }
        finally
        {
            TryDelete(dll);
        }
    }

    [Theory]
    [InlineData("computed")]
    [InlineData("auto")]
    public async Task A_factory_id_that_is_not_a_plain_literal_is_accepted_and_reported_as_unverified(string shape)
    {
        var dll = EmitDllFromSource("ComputedPlugin", FactorySource(IdProperty(shape, "computed-id")), release: true);
        try
        {
            var logger = new RecordingLogger();
            var validator = new PluginPreflightValidator(logger, Reeve.Application.Versioning.HostRuntimeVersion.Current);

            var result = await validator.ValidateAsync(dll, new PreflightManifest("another-id", [], null), HostVersion, CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Success>();
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information
                    && e.Message.Contains("TestEmit.PluginFactory") && e.Message.Contains("another-id"),
                "an id that was not checked must be visible to the operator, not silently treated as matching");
        }
        finally
        {
            TryDelete(dll);
        }
    }

    [Fact]
    public async Task A_factory_whose_literal_cannot_be_read_from_metadata_is_refused_not_passed()
    {
        var dll = EmitDllFromSource("DamagedPlugin", FactorySource(IdProperty("expression", "damaged-id")), release: true);
        try
        {
            var bytes = await File.ReadAllBytesAsync(dll);
            var patched = 0;
            for (var i = 0; i + 5 < bytes.Length; i++)
            {
                if (bytes[i] == 0x72 && bytes[i + 4] == 0x70 && bytes[i + 5] == 0x2A)
                {
                    bytes[i + 1] = bytes[i + 2] = bytes[i + 3] = 0xFF;
                    patched++;
                }
            }

            patched.Should().BeGreaterThan(0, "the emitted getter has to be found for this test to mean anything");
            await File.WriteAllBytesAsync(dll, bytes);

            var result = await sut.ValidateAsync(dll, new PreflightManifest("damaged-id", [], null), HostVersion, CancellationToken.None);

            var failure = result.Should().BeOfType<PreflightValidationResult.Failure>().Subject;
            failure.Reason.Code.Should().Be(PreflightValidationFailure.Codes.AssemblyUnreadable);
        }
        finally
        {
            TryDelete(dll);
        }
    }

    private static string IdProperty(string shape, string id) => shape switch
    {
        "expression" => $"public string PluginTypeId => \"{id}\";",
        "block" => $"public string PluginTypeId {{ get {{ return \"{id}\"; }} }}",
        "const" => $"private const string Id = \"{id}\"; public string PluginTypeId => Id;",
        "computed" => $"public string PluginTypeId => System.Environment.GetEnvironmentVariable(\"X\") ?? \"{id}\";",
        "auto" => $"public string PluginTypeId {{ get; }} = \"{id}\";",
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    private static string FactorySource(string idProperty) => $$"""
using System;
using System.Collections.Generic;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace TestEmit
{
    public sealed class PluginFactory : IPluginFactory
    {
        {{idProperty}}
        public string DisplayName => "Emitted";
        public string Description => "Emitted fixture";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid id, IReadOnlyDictionary<string, string> cfg, IPluginHostServices host)
            => throw new NotSupportedException();
    }
}
""";

    private sealed class RecordingLogger : ILogger<PluginPreflightValidator>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task Missing_assembly_file_fails_with_assembly_missing_which_judges_no_artifact()
    {
        var manifest = new PreflightManifest("any", [], null);
        var result = await sut.ValidateAsync("/nonexistent/path/plugin.dll", manifest, HostVersion, CancellationToken.None);

        result.Should().BeOfType<PreflightValidationResult.Failure>();
        ((PreflightValidationResult.Failure)result).Reason.Code
            .Should().Be(PreflightValidationFailure.Codes.AssemblyMissing);
    }

    [Fact]
    public async Task An_assembly_the_host_cannot_open_fails_with_assembly_missing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "file modes are a Unix notion");
        var directory = Directory.CreateTempSubdirectory("preflight_unreadable_").FullName;
        var path = Path.Combine(directory, "plugin.dll");
        try
        {
            await File.WriteAllBytesAsync(path, [0x4d, 0x5a]);
            File.SetUnixFileMode(path, UnixFileMode.None);
            Assert.SkipWhen(CanRead(path), "running as a user who reads any file");

            var result = await sut.ValidateAsync(path, new PreflightManifest("any", [], null), HostVersion, CancellationToken.None);

            ((PreflightValidationResult.Failure)result).Reason.Code
                .Should().Be(PreflightValidationFailure.Codes.AssemblyMissing);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_partial_type_load_is_refused_rather_than_passed()
    {
        var fixtureDll = Path.GetFullPath(Path.Combine(
            FixturesRoot, "PluginWithPartialTypeLoad", "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework, "PluginWithPartialTypeLoad.dll"));
        Assert.SkipWhen(!File.Exists(fixtureDll), $"PluginWithPartialTypeLoad.dll not found at {fixtureDll}");

        var dir = Directory.CreateTempSubdirectory("preflight_partial_").FullName;
        try
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(fixtureDll)!))
            {
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
            }

            var missing = Path.Combine(dir, "PluginWithPartialTypeLoad.Missing.dll");
            if (File.Exists(missing))
            {
                File.Delete(missing);
            }

            var result = await sut.ValidateAsync(
                Path.Combine(dir, "PluginWithPartialTypeLoad.dll"),
                new PreflightManifest("partial-type-load", [], null),
                HostVersion,
                CancellationToken.None);

            var failure = result.Should().BeOfType<PreflightValidationResult.Failure>(
                "the reload pre-flight reads types by metadata alone, so it cannot keep what the loader census keeps").Subject;
            failure.Reason.Code.Should().BeOneOf(
                PreflightValidationFailure.Codes.AssemblyMissing,
                PreflightValidationFailure.Codes.AssemblyUnreadable);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static bool CanRead(string path)    {
        try
        {
            using var _ = File.OpenRead(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Corrupt_dll_fails_with_assembly_unreadable()
    {
        var tempPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(tempPath, [0x00, 0x01, 0x02, 0x03]);

            var manifest = new PreflightManifest("any", [], null);
            var result = await sut.ValidateAsync(tempPath, manifest, HostVersion, CancellationToken.None);

            result.Should().BeOfType<PreflightValidationResult.Failure>();
            ((PreflightValidationResult.Failure)result).Reason.Code
                .Should().Be(PreflightValidationFailure.Codes.AssemblyUnreadable);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static async Task<string> BuildSingleFactoryValidDll()
    {
        const string source = """
using System;
using System.Collections.Generic;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace TestEmit
{
    public sealed class SingleValidFactory : IPluginFactory
    {
        public string PluginTypeId => "single-valid-fixture";
        public string DisplayName => "Single Valid";
        public string Description => "Single valid fixture";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid id, IReadOnlyDictionary<string, string> cfg, IPluginHostServices host)
            => throw new NotSupportedException();
    }
}
""";
        return await EmitDllFromSource("SingleValidPlugin", source);
    }

    private static async Task<string> BuildDllWithSentinelStaticConstructor(string sentinelFilePath)
    {
        string source = $$"""
using System;
using System.Collections.Generic;
using System.IO;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace TestEmit
{
    public sealed class SentinelFactory : IPluginFactory
    {
        static SentinelFactory()
        {
            // If the validator JIT-loads this type, the sentinel file will appear.
            File.WriteAllText("{{sentinelFilePath}}", "SENTINEL");
        }

        public string PluginTypeId => "sentinel-plugin";
        public string DisplayName => "Sentinel";
        public string Description => "Sentinel fixture";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid id, IReadOnlyDictionary<string, string> cfg, IPluginHostServices host)
            => throw new NotSupportedException();
    }
}
""";
        return await EmitDllFromSource("SentinelPlugin", source);
    }

    private static string EmitDllFromSource(string assemblyName, string source, bool release)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: release ? OptimizationLevel.Release : OptimizationLevel.Debug,
                nullableContextOptions: NullableContextOptions.Enable));

        var outputDir = Path.Combine(Path.GetTempPath(), $"pma4-emit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputDir);
        var dllPath = Path.Combine(outputDir, $"{assemblyName}.dll");
        var emitted = compilation.Emit(dllPath);
        if (!emitted.Success)
        {
            throw new InvalidOperationException(
                $"Emit failed for {assemblyName}:\n{string.Join('\n', emitted.Diagnostics)}");
        }

        return dllPath;
    }

    private static Task<string> EmitDllFromSource(string assemblyName, string source)
        => Task.FromResult(EmitDllFromSource(assemblyName, source, release: false));

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void RequireFixture()
    {
        Assert.True(File.Exists(FixtureDllPath),
            $"Fixture DLL not found at {FixtureDllPath}. Build the PluginForPreflight fixture project first.");
    }
}
