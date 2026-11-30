using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginOrphanArtifactBootReporterTests : IDisposable
{
    private const string OrphanTypeId = "acme.uninstalled-thermostat";
    private const string InstalledTypeId = "acme.still-installed";
    private const string BundledTypeId = "reeve.example";

    private readonly List<string> _tempRoots = new();

    private string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "PluginOrphanReportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _tempRoots.Add(root);
        return root;
    }

    private static string WriteInstall(string root, string pluginTypeId, string version = "1.0.0")
    {
        var dir = Path.Combine(root, Guid.NewGuid().ToString("D"), version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{version}}",
              "displayName": "Test",
              "loader": "wasm",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "1.0.0",
              "permissions": []
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        return dir;
    }

    private static IReadOnlyList<string> TypeIdsOnDisk(string root) =>
        InstalledPluginManifest.ScanInstallRoot(Path.GetFullPath(root))
            .Select(m => m.PluginTypeId)
            .ToList();

    private static IReadOnlyList<string> EntriesUnder(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

    private static PluginOrphanArtifactBootReporter Reporter(
        FakePluginInstallationRecords records,
        string bundledRoot,
        string? installRoot,
        ILogger<PluginOrphanArtifactBootReporter> logger) =>
        new(
            records,
            Options.Create(new PluginsOptions
            {
                PluginsDirectory = bundledRoot,
                CustomPluginsDirectory = installRoot,
            }),
            logger);

    public void Dispose()
    {
        foreach (var root in _tempRoots.Where(Directory.Exists))
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task An_artifact_no_installation_row_accounts_for_is_named_in_the_report()
    {
        var records = new FakePluginInstallationRecords();
        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        var orphanDir = WriteInstall(installRoot, OrphanTypeId);
        var logger = new RecordingLogger();

        var reported = await Reporter(records, bundledRoot, installRoot, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(1);
        logger.Warnings.Should().ContainSingle().Which.Should()
            .Contain(orphanDir, "an operator cannot act on a report that does not say which directory it means")
            .And.Contain(OrphanTypeId)
            .And.Contain("no installation record")
            .And.Contain("Nothing was deleted",
                "the line has to say what was NOT done, or the next reader restores a delete to match it");
        Directory.Exists(orphanDir).Should().BeTrue();
    }

    [Fact]
    public void Install_roots_that_overlap_the_bundled_root_are_not_reportable()
    {
        var parentRoot = CreateRoot();
        var childRoot = Path.Combine(parentRoot, "bundled");
        Directory.CreateDirectory(childRoot);

        PluginOrphanArtifactBootReporter.ResolveReportableInstallRoot(new PluginsOptions
        {
            PluginsDirectory = childRoot + Path.DirectorySeparatorChar,
            CustomPluginsDirectory = parentRoot,
        }).Should().BeNull("a recursive install-root scan must not sweep the nested bundled tree");
    }

    [Fact]
    public async Task An_artifact_with_no_installation_row_is_reported_but_never_deleted()
    {
        var records = new FakePluginInstallationRecords();
        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        var inUseDir = WriteInstall(installRoot, "camera-go2rtc");
        var before = EntriesUnder(installRoot);
        var logger = new RecordingLogger();

        var reported = await Reporter(records, bundledRoot, installRoot, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(1);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("camera-go2rtc");
        Directory.Exists(inUseDir).Should().BeTrue(
            "an absent installation row does not prove the artifact is unused; the plugin can still be serving "
            + "through a plane whose tables this pass never reads");
        EntriesUnder(installRoot).Should().Equal(before);
    }

    [Fact]
    public async Task Nothing_on_disk_is_removed_even_when_every_artifact_is_unaccounted_for()
    {
        var records = new FakePluginInstallationRecords();
        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        WriteInstall(installRoot, OrphanTypeId);
        WriteInstall(installRoot, "camera-go2rtc", "2.1.0");
        var before = EntriesUnder(installRoot);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var logger = new RecordingLogger();

        var reported = await Reporter(records, bundledRoot, installRoot, logger)
            .ReportAsync(CancellationToken.None);

        reported.Should().Be(2, "both artifacts are named, which is what makes the survival below load-bearing");
        EntriesUnder(installRoot).Should().Equal(before,
            "every file and directory present before the pass is present after it, byte-path for byte-path");
        deleter.ReceivedCalls().Should().BeEmpty(
            "the report must not reach the deleter either, not even for a single type id");
    }

    [Fact]
    public async Task An_artifact_with_a_matching_installation_row_is_not_reported_and_the_boot_stays_quiet()
    {
        var records = new FakePluginInstallationRecords();
        records.Add(InstalledTypeId);

        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        WriteInstall(installRoot, InstalledTypeId);
        var logger = new RecordingLogger();

        var reported = await Reporter(records, bundledRoot, installRoot, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(0);
        TypeIdsOnDisk(installRoot).Should().ContainSingle().Which.Should().Be(InstalledTypeId);
        logger.Warnings.Should().BeEmpty("a healthy boot that raises a warning trains the operator to ignore it");
        logger.Infos.Should().ContainSingle().Which.Should().Contain("accounted for");
    }

    [Fact]
    public async Task A_bundled_artifact_is_not_reported_for_having_no_installation_row()
    {
        var records = new FakePluginInstallationRecords();
        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        WriteInstall(bundledRoot, BundledTypeId);
        var orphanDir = WriteInstall(installRoot, OrphanTypeId);
        var logger = new RecordingLogger();

        var reported = await Reporter(records, bundledRoot, installRoot, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(1, "the pass still ran and still named the genuine orphan");
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(OrphanTypeId);
        logger.AllText.Should().NotContain(BundledTypeId,
            "a bundled plugin has no installation row by construction, so 'no row' cannot mean 'unaccounted for'");
        TypeIdsOnDisk(bundledRoot).Should().ContainSingle().Which.Should().Be(BundledTypeId);
        Directory.Exists(orphanDir).Should().BeTrue("the named orphan is reported, not removed");
    }

    [Fact]
    public async Task A_bundled_directory_is_left_out_of_a_report_of_its_own_type_id()
    {
        var records = new FakePluginInstallationRecords();
        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        var bundledDir = WriteInstall(bundledRoot, BundledTypeId);
        var shadowingDir = WriteInstall(installRoot, BundledTypeId, "2.0.0");
        var logger = new RecordingLogger();

        var reported = await Reporter(records, bundledRoot, installRoot, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(1);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(shadowingDir);
        logger.AllText.Should().NotContain(bundledDir,
            "the image's own directory is not the operator's to reconcile against the installation table");
        Directory.Exists(bundledDir).Should().BeTrue();
        Directory.Exists(shadowingDir).Should().BeTrue();
    }

    [Fact]
    public async Task Nothing_is_reported_when_the_install_root_is_also_the_bundled_root()
    {
        var records = new FakePluginInstallationRecords();
        var singleRoot = CreateRoot();
        WriteInstall(singleRoot, OrphanTypeId);
        var logger = new RecordingLogger();

        var reported = await Reporter(records, singleRoot, installRoot: null, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(0);
        logger.Warnings.Should().BeEmpty();
        logger.AllText.Should().NotContain(OrphanTypeId, "a refusal reports nothing, not even a clean scan");
        TypeIdsOnDisk(singleRoot).Should().ContainSingle().Which.Should().Be(OrphanTypeId);
    }

    [Fact]
    public async Task A_failed_installation_read_reports_nothing()
    {
        var records = new FakePluginInstallationRecords();
        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        WriteInstall(installRoot, OrphanTypeId);
        var logger = new RecordingLogger();

        records.Fault = () => new InvalidOperationException("the installation table is unreadable");

        var reported = await Reporter(records, bundledRoot, installRoot, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(0);
        logger.Warnings.Should().BeEmpty();
        logger.AllText.Should().NotContain(OrphanTypeId);
        logger.Errors.Should().ContainSingle().Which.Should().Contain("reporting NOTHING this boot");
        TypeIdsOnDisk(installRoot).Should().ContainSingle().Which.Should().Be(OrphanTypeId);
    }

    [Fact]
    public async Task A_row_differing_from_the_manifest_by_case_and_padding_counts_as_installed()
    {
        var records = new FakePluginInstallationRecords();
        records.AddStoredAs("  " + InstalledTypeId.ToUpperInvariant() + "  ");

        var bundledRoot = CreateRoot();
        var installRoot = CreateRoot();
        WriteInstall(installRoot, InstalledTypeId);
        var logger = new RecordingLogger();

        var reported = await Reporter(records, bundledRoot, installRoot, logger).ReportAsync(CancellationToken.None);

        reported.Should().Be(0,
            "an installed plugin whose row spells its id differently is still installed, and reporting it as "
            + "unaccounted for is a false alarm an operator would eventually act on");
        logger.Warnings.Should().BeEmpty();
        TypeIdsOnDisk(installRoot).Should().ContainSingle().Which.Should().Be(InstalledTypeId);
    }

    private sealed class RecordingLogger : ILogger<PluginOrphanArtifactBootReporter>
    {
        private readonly List<(LogLevel Level, string Text)> _entries = new();

        public string AllText
        {
            get { lock (_entries) return string.Join("\n", _entries.Select(e => e.Text)); }
        }

        public IReadOnlyList<string> Warnings => AtLevel(LogLevel.Warning);

        public IReadOnlyList<string> Infos => AtLevel(LogLevel.Information);

        public IReadOnlyList<string> Errors => AtLevel(LogLevel.Error);

        private IReadOnlyList<string> AtLevel(LogLevel level)
        {
            lock (_entries)
                return _entries.Where(e => e.Level == level).Select(e => e.Text).ToList();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add((logLevel, formatter(state, exception) + " " + exception));
        }
    }
}
