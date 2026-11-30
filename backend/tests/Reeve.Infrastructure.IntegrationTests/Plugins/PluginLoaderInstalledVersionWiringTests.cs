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
public sealed class PluginLoaderInstalledVersionWiringTests : IDisposable
{
    private const string TypeId = "acme";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "reeve-loader-install-" + Guid.NewGuid().ToString("N"));

    private static readonly IOptions<PluginsOptions> DefaultOptions = Options.Create(new PluginsOptions());
    private static readonly IOptions<PluginOAuthOptions> DefaultOAuthOptions = Options.Create(new PluginOAuthOptions());

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string WriteVersionDir(
        string version, string typeId = TypeId, bool refusedDeployment = false, Guid? repositoryId = null)
    {
        var dir = Path.Combine(_root, (repositoryId ?? RepositoryId).ToString(), version);
        Directory.CreateDirectory(dir);
        var deployment = refusedDeployment ? """, "deployment": { "schemaVersion": 1, "workloads": [ { "id": "" } ] }""" : "";
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{typeId}}",
              "version": "{{version}}",
              "displayName": "Acme",
              "dllAssetName": "Reeve.Plugins.Acme.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"{{deployment}}
            }
            """);
        return dir;
    }

    private static PluginLoader Loader(
        string databaseName, ILogger<PluginLoader> logger, PluginsOptions? options = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName))
            .UseTimescaleDb());

        return new PluginLoader(
            logger, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            options is null ? DefaultOptions : Options.Create(options), DefaultOAuthOptions, TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()));
    }

    private static async Task<ReeveDbContext> DbWithInstallationAsync(string databaseName, string installedVersion)
    {
        var db = await TestDbContextFactory.CreateAsync(databaseName);
        db.PluginInstallations.Add(new PluginInstallation(
            RepositoryId, TypeId, installedVersion, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        return db;
    }

    [Fact]
    public async Task Load_prefers_the_installed_version_over_a_higher_directory()
    {
        WriteVersionDir("2.15.5");
        WriteVersionDir("2.18.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await DbWithInstallationAsync(databaseName, "2.15.5");
        var logger = new RecordingLogger();

        Loader(databaseName, logger).Load(_root);

        logger.AllText.Should().Contain("resolved to the INSTALLED version 2.15.5");
        logger.AllText.Should().NotContain("resolved to the HIGHEST version");
    }

    [Fact]
    public async Task Load_falls_back_to_the_highest_when_no_installation_record_exists()
    {
        WriteVersionDir("2.15.5");
        WriteVersionDir("2.18.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var logger = new RecordingLogger();

        Loader(databaseName, logger).Load(_root);

        logger.AllText.Should().Contain("resolved to the HIGHEST version 2.18.0");
        logger.AllText.Should().Contain("(none recorded)");
    }

    [Fact]
    public async Task Load_refuses_the_type_entirely_when_the_installation_names_an_absent_version()
    {
        WriteVersionDir("2.15.5");
        WriteVersionDir("2.18.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await DbWithInstallationAsync(databaseName, "2.17.0");
        var logger = new RecordingLogger();

        Loader(databaseName, logger).Load(_root);

        logger.Errors.Should().ContainSingle().Which.Should()
            .Contain("is NOT loaded").And.Contain("2.17.0").And.Contain("2.15.5").And.Contain("2.18.0");
        logger.AllText.Should().NotContain("resolved to the");
    }

    [Fact]
    public async Task A_padded_installation_row_for_one_type_does_not_wipe_the_pin_for_another()
    {
        WriteVersionDir("2.15.5");
        WriteVersionDir("2.18.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await DbWithInstallationAsync(databaseName, "2.15.5");
        var unrelated = new PluginInstallation(RepositoryId, "widget", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginInstallations.Add(unrelated);
        db.Entry(unrelated).Property(i => i.PluginTypeId).CurrentValue = " widget ";
        await db.SaveChangesAsync();
        var logger = new RecordingLogger();

        Loader(databaseName, logger).Load(_root);

        logger.AllText.Should().Contain("resolved to the INSTALLED version 2.15.5");
        logger.AllText.Should().NotContain("resolved to the HIGHEST version");
    }

    private PluginsOptions InstallRootOptions() => new() { CustomPluginsDirectory = _root };

    private static readonly Guid OtherRepositoryId = Guid.Parse("66666666-7777-8888-9999-000000000000");

    [Fact]
    public async Task A_type_with_no_record_in_the_install_root_is_not_loaded_and_its_files_are_removed()
    {
        var old = WriteVersionDir("2.15.5");
        var newer = WriteVersionDir("2.18.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var logger = new RecordingLogger();

        Loader(databaseName, logger, InstallRootOptions()).Load(_root);

        Directory.Exists(old).Should().BeFalse();
        Directory.Exists(newer).Should().BeFalse();
        logger.AllText.Should().Contain("has no install record").And.NotContain("resolved to the HIGHEST version");
    }

    [Fact]
    public async Task A_recorded_type_is_untouched_while_an_unrecorded_one_beside_it_is_removed()
    {
        var recordedOld = WriteVersionDir("2.15.5");
        var recordedNew = WriteVersionDir("2.18.0");
        var unrecorded = WriteVersionDir("1.0.5", typeId: "unifi", repositoryId: OtherRepositoryId);
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await DbWithInstallationAsync(databaseName, "2.15.5");

        Loader(databaseName, new RecordingLogger(), InstallRootOptions()).Load(_root);

        Directory.Exists(recordedOld).Should().BeTrue();
        Directory.Exists(recordedNew).Should().BeTrue("the loader never prunes a recorded type; retention does, after an update");
        Directory.Exists(unrecorded).Should().BeFalse();
    }

    [Fact]
    public async Task A_padded_and_an_unpadded_row_of_one_type_resolve_to_the_newest_and_do_not_fail_the_boot()
    {
        WriteVersionDir("1.0.0", repositoryId: OtherRepositoryId);
        WriteVersionDir("2.0.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        db.PluginInstallations.Add(new PluginInstallation(RepositoryId, TypeId, "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(2)));
        await db.SaveChangesAsync();
        var older = new PluginInstallation(OtherRepositoryId, TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!.SetValue(older, TypeId + " ");
        db.PluginInstallations.Add(older);
        await db.SaveChangesAsync();
        var logger = new RecordingLogger();

        var act = () => Loader(databaseName, logger).Load(_root);

        act.Should().NotThrow("two rows of one type are one type");
        logger.AllText.Should().Contain("resolved to the INSTALLED version 2.0.0");
    }

    [Fact]
    public async Task A_padded_and_an_unpadded_row_of_one_type_give_the_signing_map_the_newest_record()
    {
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var now = DateTimeOffset.UnixEpoch.AddDays(30);
        foreach (var (repository, name) in new[] { (RepositoryId, "repo-new"), (OtherRepositoryId, "repo-old") })
        {
            db.PluginRepositories.Add(new PluginRepository(
                repository, name, name, null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), now));
        }

        await db.SaveChangesAsync();
        const string manifest = """{"pluginTypeId":"acme","dllAssetName":"Reeve.Plugins.Acme.dll"}""";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), RepositoryId, "2.0.0", now, manifest, "https://example.test/2", new string('a', 64), false, now));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), OtherRepositoryId, "1.0.0", now, manifest, "https://example.test/1", new string('b', 64), false, now));
        var newer = new PluginInstallation(RepositoryId, TypeId, "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(2));
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!.SetValue(newer, TypeId + " ");
        db.PluginInstallations.Add(newer);
        await db.SaveChangesAsync();
        var older = new PluginInstallation(OtherRepositoryId, TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginInstallations.Add(older);
        await db.SaveChangesAsync();

        var signing = Loader(databaseName, new RecordingLogger()).LoadSigningInfo(_root);

        signing.Should().ContainKey("reeve.plugins.acme.dll").WhoseValue.InstallationId.Should().Be(newer.Id);
    }

    [Fact]
    public void An_unreadable_install_record_fails_the_load_and_removes_nothing()
    {
        var old = WriteVersionDir("2.15.5");
        var logger = new RecordingLogger();

        var act = () => Loader("no_such_database_" + Guid.NewGuid().ToString("N"), logger, InstallRootOptions()).Load(_root);

        act.Should().Throw<Exception>("the highest version on disk is a guess about which one was installed");
        Directory.Exists(old).Should().BeTrue("a failed read says nothing about which types are recorded");
    }

    [Fact]
    public async Task The_image_directory_is_never_judged_by_the_record()
    {
        var bundled = WriteVersionDir("2.15.5");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var installRoot = Directory.CreateTempSubdirectory("reeve-loader-custom-").FullName;
        try
        {
            var options = new PluginsOptions { PluginsDirectory = _root, CustomPluginsDirectory = installRoot };

            Loader(databaseName, new RecordingLogger(), options).Load(_root);

            Directory.Exists(bundled).Should().BeTrue("bundled plugins ship in the image and have no installation record by design");
        }
        finally
        {
            Directory.Delete(installRoot, recursive: true);
        }
    }

    [Fact]
    public async Task A_version_that_is_kept_but_not_loaded_logs_no_error_for_its_refused_deployment()
    {
        WriteVersionDir("2.15.5", refusedDeployment: true);
        WriteVersionDir("2.18.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await DbWithInstallationAsync(databaseName, "2.18.0");
        var logger = new RecordingLogger();

        Loader(databaseName, logger).Load(_root);

        logger.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task The_version_that_loads_still_logs_its_refused_deployment_at_error()
    {
        WriteVersionDir("2.15.5");
        WriteVersionDir("2.18.0", refusedDeployment: true);
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await DbWithInstallationAsync(databaseName, "2.18.0");
        var logger = new RecordingLogger();

        Loader(databaseName, logger).Load(_root);

        logger.Errors.Should().ContainSingle().Which.Should().Contain("2.18.0").And.Contain("REFUSES");
    }

    [Fact]
    public async Task The_installed_version_wins_over_a_grant_that_disagrees()
    {
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme", "2.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.PluginGrants.Add(new PluginGrant(
            Guid.NewGuid(), "acme", [], [], [], DateTimeOffset.UtcNow, installedVersion: "9.9.9"));
        await db.SaveChangesAsync();

        var versions = PluginLoader.LoadInstalledVersionsByTypeId(db);

        versions.Should().ContainKey("acme").WhoseValue.Should().Be("2.0.0",
            "the installation record is authoritative even when a grant for the same type disagrees");
    }

    private sealed class RecordingLogger : ILogger<PluginLoader>
    {
        private readonly List<(LogLevel Level, string Text)> _entries = new();

        public string AllText
        {
            get { lock (_entries) return string.Join("\n", _entries.Select(e => e.Text)); }
        }

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_entries)
                    return _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Text).ToList();
            }
        }

        public IReadOnlyList<string> Errors
        {
            get
            {
                lock (_entries)
                    return _entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text).ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task A_record_stored_with_padding_still_counts_as_a_record()
    {
        var dir = WriteVersionDir("2.18.0");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var record = new PluginInstallation(RepositoryId, TypeId, "2.18.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!.SetValue(record, TypeId + " ");
        db.PluginInstallations.Add(record);
        await db.SaveChangesAsync();

        var logger = new RecordingLogger();

        Loader(databaseName, logger, InstallRootOptions()).Load(_root);

        Directory.Exists(dir).Should().BeTrue("PluginInstallationPrecedence.Pick matches this row for the type");
        logger.Warnings.Should().NotContain(w => w.Contains("no install record"), "the padded row is the record, not a missing one");
    }

    [Fact]
    public async Task A_stray_manifest_above_the_version_level_removes_no_recorded_version()
    {
        var recorded = WriteVersionDir("2.18.0");
        var repoDir = Path.Combine(_root, RepositoryId.ToString());
        File.WriteAllText(Path.Combine(repoDir, "reeve-plugin.json"),
            """{ "pluginTypeId": "stray", "version": "0.1.0", "displayName": "S", "dllAssetName": "Reeve.Plugins.S.dll", "sha256": "0000000000000000000000000000000000000000000000000000000000000000" }""");
        var databaseName = "loader_installed_" + Guid.NewGuid().ToString("N");
        await using var db = await DbWithInstallationAsync(databaseName, "2.18.0");

        Loader(databaseName, new RecordingLogger(), InstallRootOptions()).Load(_root);

        Directory.Exists(recorded).Should().BeTrue();
    }
}
