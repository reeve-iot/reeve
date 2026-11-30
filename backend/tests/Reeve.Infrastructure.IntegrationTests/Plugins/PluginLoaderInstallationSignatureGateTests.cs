using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginLoaderInstallationSignatureGateTests : IDisposable
{
    private const string PluginTypeId = "duplicate-id";
    private const string DllAssetName = "AcmeFooAdapter.dll";
    private const string Version = "1.0.0";

    private static readonly Guid RepositoryId = Guid.Parse("6f1d3a2e-9b47-4c15-8e30-2a5b7c9d1e04");

    private readonly string _databaseName = "loader_siggate_" + Guid.NewGuid().ToString("N");
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "reeve-loader-siggate-" + Guid.NewGuid().ToString("N"));

    private static IOptions<PluginOAuthOptions> OAuthOptions => Options.Create(new PluginOAuthOptions());

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string FixtureOutputDir()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework));
    }

    private static void RequireFixture() =>
        Directory.Exists(FixtureOutputDir()).Should().BeTrue(
            "the PluginWithDuplicateId fixture must be built alongside this suite (it is a ProjectReference in "
            + "the csproj); without it every test here would pass having asserted nothing. Missing: "
            + FixtureOutputDir());

    private void LayOutInstalledPlugin()
    {
        var installDir = Path.Combine(_root, RepositoryId.ToString("D"), Version);
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOutputDir(), "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(Path.Combine(installDir, "PluginWithDuplicateId.dll"), Path.Combine(installDir, DllAssetName));

        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{PluginTypeId}}",
              "version": "{{Version}}",
              "displayName": "Acme Foo",
              "dllAssetName": "{{DllAssetName}}",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
    }

    private async Task<ReeveDbContext> SeedAsync(bool installed)
    {
        var db = await TestDbContextFactory.CreateAsync(_databaseName);
        db.PluginRepositories.Add(new PluginRepository(
            RepositoryId, "registry.example/acme-foo", "Acme Foo", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), RepositoryId, Version, DateTimeOffset.UnixEpoch,
            $$"""
            {
              "pluginTypeId": "{{PluginTypeId}}", "version": "{{Version}}", "displayName": "Acme Foo",
              "dllAssetName": "{{DllAssetName}}", "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """,
            "registry.example/acme-foo:1.0.0", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));

        if (installed)
        {
            db.PluginInstallations.Add(new PluginInstallation(
                RepositoryId, PluginTypeId, Version, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        }
        await db.SaveChangesAsync();
        return db;
    }

    private IServiceScopeFactory ScopeFactory()
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb());
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private PluginLoader Loader(ILogger<PluginLoader> logger, bool requireSignature) =>
        new(logger, ScopeFactory(),
            Options.Create(new PluginsOptions { RequireSignature = requireSignature }), OAuthOptions, TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(ScopeFactory()));

    [Fact]
    public async Task An_installed_type_with_no_instance_row_is_still_refused_when_it_cannot_be_verified()
    {
        RequireFixture();
        LayOutInstalledPlugin();
        await using var db = await SeedAsync(installed: true);
        (await db.PluginInstances.CountAsync(i => i.PluginTypeId == PluginTypeId))
            .Should().Be(0, "zero instances is an ordinary state");
        var logger = new CapturedLogger();

        var (factories, _, _, _, _, _) = Loader(logger, requireSignature: true).Load(_root);

        factories.Should().NotContainKey(PluginTypeId,
            "RequireSignature is on and nothing can verify this artifact, so it must not run");
        logger.Text.Should().Contain("Refusing to load").And.Contain(DllAssetName);
    }

    [Fact]
    public async Task A_dll_belonging_to_no_installed_type_is_still_allowed_as_an_unregistered_drop()
    {
        RequireFixture();
        LayOutInstalledPlugin();
        await using var db = await SeedAsync(installed: false);
        var logger = new CapturedLogger();

        var (factories, _, _, _, _, _) = Loader(logger, requireSignature: true).Load(_root);

        factories.Should().ContainKey(PluginTypeId, "a manually placed dev plugin is not covered by this gate");
        logger.Text.Should().NotContain("Refusing to load");
    }

    [Fact]
    public async Task The_recomputed_verdict_is_written_back_onto_the_installation_record()
    {
        RequireFixture();
        LayOutInstalledPlugin();
        await using var db = await SeedAsync(installed: true);

        Loader(new CapturedLogger(), requireSignature: false).Load(_root);

        var installation = await Poll();
        installation.SignatureStatus.Should().Be(SignatureStatus.Unsigned,
            "no key is configured for this repository, and that verdict belongs on the artifact's own record");
    }

    private async Task<PluginInstallation> Poll()
    {
        var row = await ReadInstallationAsync();
        for (var attempt = 0; attempt < 100 && row.SignatureStatus == SignatureStatus.Unknown; attempt++)
        {
            await Task.Delay(50);
            row = await ReadInstallationAsync();
        }
        return row;
    }

    private async Task<PluginInstallation> ReadInstallationAsync()
    {
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb()
            .Options);
        return await db.PluginInstallations.AsNoTracking()
            .SingleAsync(i => i.PluginTypeId == PluginTypeId);
    }

    private sealed class CapturedLogger : ILogger<PluginLoader>
    {
        private readonly List<string> _lines = new();

        public string Text { get { lock (_lines) return string.Join("\n", _lines); } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }
}
