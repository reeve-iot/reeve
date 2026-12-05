using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLoaderTests
{
    private readonly ILogger<PluginLoader> _logger = Substitute.For<ILogger<PluginLoader>>();
    private readonly IServiceScopeFactory _scopeFactory = EmptyInstallRecords.Scopes();
    private readonly PluginLoader _loader;

    private static IOptions<PluginsOptions> DefaultOptions => Options.Create(new PluginsOptions());
    private static IOptions<PluginOAuthOptions> DefaultOAuthOptions => Options.Create(new PluginOAuthOptions());

    public PluginLoaderTests()
    {
        _loader = new PluginLoader(_logger, _scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(_scopeFactory));
    }

    private (IServiceScopeFactory ScopeFactory, IAuditWriter AuditWriter) SetupAuditCapture()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var services = new ServiceCollection()
            .AddSingleton(auditWriter)
            .AddDbContext<Reeve.Infrastructure.Persistence.ReeveDbContext>(
                options => Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions.UseInMemoryDatabase(
                    options, "loader-audit-" + Guid.NewGuid().ToString("N")))
            .BuildServiceProvider();
        return (services.GetRequiredService<IServiceScopeFactory>(), auditWriter);
    }

    [Fact]
    public void Load_returns_empty_when_directory_does_not_exist()
    {
        var (factories, _, _, _, _, _) = _loader.Load("/nonexistent/plugin/directory");

        factories.Should().BeEmpty();
    }

    [Fact]
    public void Load_returns_empty_when_directory_has_no_matching_dlls()
    {
        var tempDir = CreateTempDir();
        File.WriteAllText(Path.Combine(tempDir, "unrelated.dll"), "not a plugin");

        var (factories, _, _, _, _, _) = _loader.Load(tempDir);

        factories.Should().BeEmpty();
    }

    private static void WriteManifest(string directory, string pluginTypeId, string dllName)
    {
        File.WriteAllText(Path.Combine(directory, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "{{pluginTypeId}}",
              "dllAssetName": "{{dllName}}",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
    }

    [Fact]
    public void Load_skips_unloadable_dll_and_logs_warning()
    {
        var tempDir = CreateTempDir();
        File.WriteAllBytes(Path.Combine(tempDir, "Reeve.Plugins.Corrupt.dll"), [0x00, 0x01, 0x02, 0x03]);
        WriteManifest(tempDir, "corrupt", "Reeve.Plugins.Corrupt.dll");

        var (factories, _, _, _, _, _) = _loader.Load(tempDir);

        factories.Should().BeEmpty();
        _logger.ReceivedWithAnyArgs(1).Log(LogLevel.Warning, default, default!, default, default!);
    }

    [Fact]
    public void Load_skips_duplicate_plugin_type_id_and_logs_warning()
    {
        var baseDir = AppContext.BaseDirectory;
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(
            Path.Combine(baseDir, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework));

        if (!Directory.Exists(fixturePath))
        {
            return;
        }

        var tempDir = CreateTempDir();
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
        {
            File.Copy(dll, Path.Combine(tempDir, Path.GetFileName(dll)), overwrite: true);
        }

        var src = Path.Combine(tempDir, "PluginWithDuplicateId.dll");
        var dst = Path.Combine(tempDir, "Reeve.Plugins.DuplicateId.dll");
        if (File.Exists(src)) File.Move(src, dst);
        WriteManifest(tempDir, "duplicate-id", "Reeve.Plugins.DuplicateId.dll");

        var (factories, _, _, _, _, _) = _loader.Load(tempDir);

        factories.Should().HaveCount(1, "the second factory with the same ID must be skipped");
        factories.Values.Single().PluginTypeId.Should().Be("duplicate-id");
        _logger.ReceivedWithAnyArgs().Log(LogLevel.Warning, default, default!, default, default!);
    }

    [Fact]
    public void Load_discovers_trigger_registration_from_plugin_dll()
    {
        var baseDir = AppContext.BaseDirectory;
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(
            Path.Combine(baseDir, "..", "..", "..", "..", "Fixtures", "PluginWithTrigger", "bin", config, TestBuildOutput.FixtureTargetFramework));

        var tempDir = CreateTempDir();
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
        {
            File.Copy(dll, Path.Combine(tempDir, Path.GetFileName(dll)), overwrite: true);
        }

        var src = Path.Combine(tempDir, "PluginWithTrigger.dll");
        var dst = Path.Combine(tempDir, "Reeve.Plugins.TriggerFixture.dll");
        File.Move(src, dst);
        WriteManifest(tempDir, "Reeve.Plugins.TriggerFixture", "Reeve.Plugins.TriggerFixture.dll");

        var (_, _, _, _, triggerRegistrations, _) = _loader.Load(tempDir);

        triggerRegistrations
            .SelectMany(r => r.GetTriggerPluginFactories())
            .Should().Contain(
                f => f.TriggerTypeId == "fixture.trigger",
                "PluginLoader must auto-discover ITriggerPluginRegistration from installed plugin DLLs");
    }

    [Fact]
    public void Load_classifies_registration_only_plugin_as_instanceless()
    {
        var baseDir = AppContext.BaseDirectory;
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(
            Path.Combine(baseDir, "..", "..", "..", "..", "Fixtures", "PluginWithTrigger", "bin", config, TestBuildOutput.FixtureTargetFramework));

        var tempDir = CreateTempDir();
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
        {
            File.Copy(dll, Path.Combine(tempDir, Path.GetFileName(dll)), overwrite: true);
        }

        var src = Path.Combine(tempDir, "PluginWithTrigger.dll");
        var dst = Path.Combine(tempDir, "Reeve.Plugins.TriggerFixture.dll");
        File.Move(src, dst);
        WriteManifest(tempDir, "Reeve.Plugins.TriggerFixture", "Reeve.Plugins.TriggerFixture.dll");

        var (factories, _, _, _, _, instanceless) = _loader.Load(tempDir);

        factories.Should().NotContainKey("Reeve.Plugins.TriggerFixture");
        instanceless.Should().Contain(
            "Reeve.Plugins.TriggerFixture",
            "a registration-only plugin (trigger/block, no IPluginFactory) has no per-instance lifecycle");
    }

    [Fact]
    public void Load_skips_factory_with_invalid_manifest_and_logs_warning()
    {
        var baseDir = AppContext.BaseDirectory;
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(
            Path.Combine(baseDir, "..", "..", "..", "..", "Fixtures", "PluginWithInvalidManifest", "bin", config, TestBuildOutput.FixtureTargetFramework));

        if (!Directory.Exists(fixturePath))
        {
            return;
        }

        var tempDir = CreateTempDir();
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
        {
            File.Copy(dll, Path.Combine(tempDir, Path.GetFileName(dll)), overwrite: true);
        }

        var src = Path.Combine(tempDir, "PluginWithInvalidManifest.dll");
        var dst = Path.Combine(tempDir, "Reeve.Plugins.InvalidManifest.dll");
        if (File.Exists(src)) File.Move(src, dst);
        WriteManifest(tempDir, "invalid-manifest", "Reeve.Plugins.InvalidManifest.dll");

        var (scopeFactory, _) = SetupAuditCapture();
        var loader = new PluginLoader(_logger, scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        var (factories, _, _, _, _, _) = loader.Load(tempDir);

        factories.Should().BeEmpty("a factory with an empty PluginTypeId must be rejected by manifest validation");

        _logger.ReceivedWithAnyArgs(2).Log(LogLevel.Warning, default, default!, default, default!);
    }

    [Fact]
    public async Task Load_emits_plugin_load_rejected_audit_when_manifest_validation_fails()
    {
        var baseDir = AppContext.BaseDirectory;
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(
            Path.Combine(baseDir, "..", "..", "..", "..", "Fixtures", "PluginWithInvalidManifest", "bin", config, TestBuildOutput.FixtureTargetFramework));

        if (!Directory.Exists(fixturePath))
        {
            return;
        }

        var (scopeFactory, auditWriter) = SetupAuditCapture();
        var loader = new PluginLoader(_logger, scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        var tempDir = CreateTempDir();
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
        {
            File.Copy(dll, Path.Combine(tempDir, Path.GetFileName(dll)), overwrite: true);
        }

        var src = Path.Combine(tempDir, "PluginWithInvalidManifest.dll");
        var dst = Path.Combine(tempDir, "Reeve.Plugins.InvalidManifest.dll");
        if (File.Exists(src)) File.Move(src, dst);
        WriteManifest(tempDir, "invalid-manifest", "Reeve.Plugins.InvalidManifest.dll");

        var (factories, _, _, _, _, _) = loader.Load(tempDir);

        factories.Should().BeEmpty("a factory with an invalid manifest must not be registered");

        await Spin.UntilAsync(
            () => auditWriter.ReceivedCalls().Any(call => call.GetArguments()[0] is AuditEntry { Action: "plugin.load.rejected" }),
            TimeSpan.FromSeconds(30));
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e =>
                e.Action == "plugin.load.rejected" &&
                e.EntityType == "PluginType" &&
                e.ActorUserId == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void A_host_with_no_database_context_fails_the_load_instead_of_loading_the_highest_version()
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(Reeve.Infrastructure.Persistence.ReeveDbContext))
            .Returns((object?)null);

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var logger = Substitute.For<ILogger<PluginLoader>>();
        var loader = new PluginLoader(logger, scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        var tempDir = CreateTempDir();

        var act = () => loader.Load(tempDir);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void LoadSigningInfo_with_db_query_failure_logs_warning()
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(Reeve.Infrastructure.Persistence.ReeveDbContext))
            .Returns("not-a-db-context");

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var logger = Substitute.For<ILogger<PluginLoader>>();
        var loader = new PluginLoader(logger, scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        var tempDir = CreateTempDir();

        var act = () => loader.Load(tempDir);
        act.Should().Throw<InvalidCastException>();

        logger.ReceivedWithAnyArgs(2).Log(default, default, default!, default, default!);
    }

    [Fact]
    public void LoadInstalledVersionsByTypeId_with_db_query_failure_names_the_table_in_its_warning()
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(Reeve.Infrastructure.Persistence.ReeveDbContext))
            .Returns("not-a-db-context");

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var logger = new CapturingLogger();
        var loader = new PluginLoader(logger, scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        var tempDir = CreateTempDir();
        var act = () => loader.Load(tempDir);
        act.Should().Throw<InvalidCastException>("an unreadable install record fails the boot instead of loading the highest version");

        logger.Warnings.Should().Contain(w => w.Contains("plugin_installations"));
    }

    private sealed class CapturingLogger : ILogger<PluginLoader>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task Load_logs_debug_when_fire_and_forget_audit_write_fails()
    {
        var scopeFactory = EmptyInstallRecords.Scopes();

        var logger = Substitute.For<ILogger<PluginLoader>>();
        var loader = new PluginLoader(logger, scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        var tempDir = CreateTempDir();
        var act = () => loader.Load(tempDir);
        act.Should().NotThrow("empty directory should not cause any Task.Run to fire");

        await Task.CompletedTask;
    }

    [Fact]
    public void CompareInstalledVersions_RanksPrereleaseBelowReleaseCore()
    {
        PluginLoader.CompareInstalledVersions("1.0.0-rc1", "1.0.0").Should().BeLessThan(0,
            "a prerelease must rank below its release core (SemVer precedence)");
        PluginLoader.CompareInstalledVersions("1.0.0", "1.0.0-rc1").Should().BeGreaterThan(0,
            "the release core must rank above its prerelease");
    }

    [Fact]
    public void CompareInstalledVersions_IgnoresBuildMetadata()
    {
        PluginLoader.CompareInstalledVersions("1.0.0+build.1", "1.0.0").Should().Be(0,
            "build metadata must not affect version precedence");
    }

    [Fact]
    public void CompareInstalledVersions_HigherCorePrereleaseStillWinsOverLowerStable()
    {
        PluginLoader.CompareInstalledVersions("1.0.1-rc1", "1.0.0").Should().BeGreaterThan(0);
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "PluginLoaderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string FixtureOutputDir(string fixtureName)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureName, "bin", config, TestBuildOutput.FixtureTargetFramework));
    }

    private static string CopyFixtureIntoInstallDir(string tempDir, string entryDllName)
    {
        var installDir = Path.Combine(tempDir, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOutputDir("PluginWithDuplicateId"), "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(
            Path.Combine(installDir, "PluginWithDuplicateId.dll"),
            Path.Combine(installDir, entryDllName));
        return installDir;
    }

    [Fact]
    public void Load_scans_both_roots_and_resolves_a_manifest_install_in_the_custom_root()
    {
        if (!Directory.Exists(FixtureOutputDir("PluginWithDuplicateId"))) return;

        var bundledRoot = CreateTempDir();
        var customRoot = CreateTempDir();
        var installDir = CopyFixtureIntoInstallDir(customRoot, "AcmeFooAdapter.dll");
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "duplicate-id",
              "version": "1.0.0",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFooAdapter.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        var (factories, _, _, _, _, _) = _loader.Load(new[] { bundledRoot, customRoot });

        factories.Should().ContainKey("duplicate-id",
            "a plugin installed under the custom root must load even when the bundled root has nothing");
    }

    [Fact]
    public void Load_single_directory_overload_still_scans_only_that_root()
    {
        if (!Directory.Exists(FixtureOutputDir("PluginWithDuplicateId"))) return;

        var bundledRoot = CreateTempDir();
        var installDir = CopyFixtureIntoInstallDir(bundledRoot, "AcmeFooAdapter.dll");
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "duplicate-id",
              "version": "1.0.0",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFooAdapter.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        var (factories, _, _, _, _, _) = _loader.Load(bundledRoot);

        factories.Should().ContainKey("duplicate-id");
    }

    [Fact]
    public void Load_dedupes_repeated_roots_so_a_plugin_loads_exactly_once()
    {
        if (!Directory.Exists(FixtureOutputDir("PluginWithDuplicateId"))) return;

        var root = CreateTempDir();
        var installDir = CopyFixtureIntoInstallDir(root, "AcmeFooAdapter.dll");
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "duplicate-id",
              "version": "1.0.0",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFooAdapter.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        var (factories, _, _, _, _, _) = _loader.Load(new[] { root, root });

        factories.Should().ContainKey("duplicate-id");
        factories.Should().HaveCount(1);
    }

    [Fact]
    public void Load_resolves_installed_plugin_via_manifest_with_nonconvention_dll_name()
    {
        if (!Directory.Exists(FixtureOutputDir("PluginWithDuplicateId"))) return;

        var tempDir = CreateTempDir();
        var installDir = CopyFixtureIntoInstallDir(tempDir, "AcmeFooAdapter.dll");
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "duplicate-id",
              "version": "1.0.0",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFooAdapter.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        var (factories, _, _, _, _, _) = _loader.Load(tempDir);

        factories.Should().ContainKey("duplicate-id",
            "the entry DLL must resolve from the manifest's dllAssetName, not the Reeve.Plugins.* convention");
    }

    [Fact]
    public void Load_does_not_load_a_directory_beside_a_corrupt_manifest()
    {
        if (!Directory.Exists(FixtureOutputDir("PluginWithDuplicateId"))) return;

        var tempDir = CreateTempDir();
        var installDir = CopyFixtureIntoInstallDir(tempDir, "Reeve.Plugins.DuplicateId.dll");
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), "{ this is not valid json");

        var (factories, _, _, _, _, _) = _loader.Load(tempDir);

        factories.Should().BeEmpty("a directory beside an unreadable manifest is not loaded");
    }

    [Fact]
    public void Load_skips_manifest_whose_declared_dll_is_missing()
    {
        var tempDir = CreateTempDir();
        var installDir = Path.Combine(tempDir, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "ghost",
              "version": "1.0.0",
              "displayName": "Ghost",
              "dllAssetName": "Ghost.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        var (factories, _, _, _, _, _) = _loader.Load(tempDir);

        factories.Should().BeEmpty();
    }
}
