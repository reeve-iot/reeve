using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLayerStagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-staging-" + Guid.NewGuid().ToString("N"));
    private string InstallRoot => Path.Combine(_root, "plugins");
    private string StagingRoot => PluginLayerStaging.ResolveRoot(new PluginsOptions { CustomPluginsDirectory = InstallRoot });
    private string VersionDir => Path.Combine(InstallRoot, "repo", "1.0.0");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static void Write(string dir, string relative, string content)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f), File.ReadAllText);

    [Fact]
    public void The_staging_directory_is_fresh_empty_and_outside_the_version_directory()
    {
        using var first = PluginLayerStaging.Create(StagingRoot);
        using var second = PluginLayerStaging.Create(StagingRoot);

        Directory.Exists(first.Directory).Should().BeTrue();
        Directory.EnumerateFileSystemEntries(first.Directory).Should().BeEmpty();
        first.Directory.Should().NotBe(second.Directory);
        Path.GetFullPath(first.Directory).Should().StartWith(Path.GetFullPath(StagingRoot));
    }

    [Fact]
    public void Staging_lies_inside_the_install_root_so_a_promotion_is_a_rename_on_one_filesystem()
    {
        PluginLayerStaging.IsStaging(InstallRoot, StagingRoot).Should().BeTrue();
        PluginLayerStaging.IsStaging(InstallRoot, Path.Combine(StagingRoot, "x", "net10.0", "Reeve.Plugins.A.dll")).Should().BeTrue();
        PluginLayerStaging.IsStaging(InstallRoot, VersionDir).Should().BeFalse();
    }

    [Fact]
    public void An_install_root_nested_inside_a_scanned_root_still_hides_its_staging_from_that_scan()
    {
        var bundled = Path.Combine(_root, "bundled");
        var nestedInstallRoot = Path.Combine(bundled, "custom");
        var live = Path.Combine(nestedInstallRoot, "repo", "1.0.0");
        Write(live, "reeve-plugin.json", "{\"pluginTypeId\":\"live.type\",\"version\":\"1.0.0\",\"dllAssetName\":\"Reeve.Plugins.Live.dll\"}");
        Write(live, "Reeve.Plugins.Live.dll", "x");
        var staging = Path.Combine(nestedInstallRoot, PluginLayerStaging.DirectoryName, "crashed");
        Write(staging, "Reeve.Plugins.Left.dll", "x");
        Write(staging, "reeve-plugin.json", "{\"pluginTypeId\":\"left.type\",\"version\":\"1.0.0\",\"dllAssetName\":\"Reeve.Plugins.Left.dll\"}");

        InstalledPluginManifest.ScanInstallRoot(bundled).Select(m => m.PluginTypeId).Should().Equal("live.type");
        InstalledPluginManifest.FindConventionAssemblies(bundled, [], null).Select(Path.GetFileName).Should().Equal("Reeve.Plugins.Live.dll");
        var walked = InstalledPluginManifestCache.Walk(bundled, afterListing: null);
        walked.ManifestPaths.Should().ContainSingle().Which.Should().StartWith(live);
        walked.Directories.Should().NotBeEmpty().And.OnlyContain(stamp => !stamp.Path.Contains(PluginLayerStaging.DirectoryName));
    }

    private void WriteLeftover(string name, DateTime lastWrite)
    {
        var dir = Path.Combine(StagingRoot, name);
        Write(dir, "reeve-plugin.json", "{\"pluginTypeId\":\"leftover.type\",\"version\":\"1.0.0\",\"dllAssetName\":\"Reeve.Plugins.Left.dll\"}");
        Write(dir, "Reeve.Plugins.Left.dll", "x");
        Write(dir, "net10.0/Reeve.Plugins.Left.dll", "x");
        Directory.SetLastWriteTimeUtc(dir, lastWrite);
    }

    [Fact]
    public void No_reader_of_the_install_root_sees_a_staged_layer_even_one_a_crash_left_behind()
    {
        Write(VersionDir, "reeve-plugin.json", "{\"pluginTypeId\":\"live.type\",\"version\":\"1.0.0\",\"dllAssetName\":\"Reeve.Plugins.Live.dll\"}");
        Write(VersionDir, "Reeve.Plugins.Live.dll", "x");
        using var inFlight = PluginLayerStaging.Create(StagingRoot);
        Write(inFlight.Directory, "reeve-plugin.json", "{\"pluginTypeId\":\"staged.type\",\"version\":\"1.0.0\",\"dllAssetName\":\"Reeve.Plugins.Staged.dll\"}");
        Write(inFlight.Directory, "Reeve.Plugins.Staged.dll", "x");
        WriteLeftover("crashed", DateTime.UtcNow.AddDays(-3));

        InstalledPluginManifest.ScanInstallRoot(InstallRoot).Select(m => m.PluginTypeId).Should().Equal("live.type");
        InstalledPluginManifest.FindConventionAssemblies(InstallRoot, [], null).Select(Path.GetFileName).Should().Equal("Reeve.Plugins.Live.dll");
        InstalledPluginManifestCache.Walk(InstallRoot, afterListing: null).ManifestPaths
            .Should().NotBeEmpty().And.OnlyContain(path => !PluginLayerStaging.IsStaging(InstallRoot, path)).And.HaveCount(1);
        InstalledPluginManifestCache.Walk(InstallRoot, afterListing: null).Directories
            .Should().NotBeEmpty().And.OnlyContain(stamp => !PluginLayerStaging.IsStaging(InstallRoot, stamp.Path));
    }

    [Fact]
    public void A_crashed_install_leaves_nothing_a_reader_loads_and_the_next_install_removes_it()
    {
        WriteLeftover("crashed", DateTime.UtcNow.AddDays(-3));

        InstalledPluginManifest.ScanInstallRoot(InstallRoot).Should().BeEmpty();
        using var next = PluginLayerStaging.Create(StagingRoot);

        Directory.Exists(Path.Combine(StagingRoot, "crashed")).Should().BeFalse();
    }

    [Fact]
    public void A_refusal_deletes_the_staging_directory_and_leaves_the_live_version_directory_untouched()
    {
        Write(VersionDir, "net10.0/Plugin.dll", "live");
        Write(VersionDir, "reeve-plugin.json", "live-manifest");
        string staged;
        using (var staging = PluginLayerStaging.Create(StagingRoot))
        {
            staged = staging.Directory;
            Write(staging.Directory, "net10.0/Plugin.dll", "candidate");
            Write(staging.Directory, "net11.0/Plugin.dll", "candidate");
        }

        Directory.Exists(staged).Should().BeFalse("the one cleanup removes the staging directory");
        Snapshot(VersionDir).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [Path.Combine("net10.0", "Plugin.dll")] = "live",
            ["reeve-plugin.json"] = "live-manifest",
        }, "a refused install never reaches the version directory");
    }

    [Fact]
    public void Promoting_into_a_new_version_directory_is_one_rename_and_never_a_copy_of_the_tree()
    {
        string staged;
        using (var staging = PluginLayerStaging.Create(StagingRoot))
        {
            staged = staging.Directory;
            Write(staging.Directory, "net10.0/Plugin.dll", "a");
            Write(staging.Directory, "net11.0/deep/Plugin.dll", "b");
            Write(staging.Directory, "reeve-plugin.json", "m");

            staging.Promote(VersionDir);
        }

        Snapshot(VersionDir).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [Path.Combine("net10.0", "Plugin.dll")] = "a",
            [Path.Combine("net11.0", "deep", "Plugin.dll")] = "b",
            ["reeve-plugin.json"] = "m",
        });
        Directory.Exists(staged).Should().BeFalse();
    }

    [Fact]
    public void Promoting_over_an_existing_version_directory_replaces_the_whole_set_so_no_file_of_the_old_layout_survives()
    {
        Write(VersionDir, "Plugin.dll", "old-flat");
        Write(VersionDir, "net10.0/Plugin.pdb", "old-symbols");
        Write(VersionDir, "reeve-plugin.json", "old-manifest");
        using (var staging = PluginLayerStaging.Create(StagingRoot))
        {
            Write(staging.Directory, "net10.0/Plugin.dll", "new");
            Write(staging.Directory, "reeve-plugin.json", "new-manifest");

            staging.Promote(VersionDir);
        }

        Snapshot(VersionDir).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [Path.Combine("net10.0", "Plugin.dll")] = "new",
            ["reeve-plugin.json"] = "new-manifest",
        });
        Directory.EnumerateDirectories(StagingRoot).Where(d => d.EndsWith(".old")).Should().BeEmpty("the set moved aside is deleted");
    }

    [Fact]
    public void A_promotion_that_fails_halfway_puts_the_old_set_back_and_leaves_no_mix_of_old_and_new()
    {
        Write(VersionDir, "a.dll", "old-a");
        Write(VersionDir, "b.dll", "old-b");
        Write(VersionDir, "reeve-plugin.json", "old-manifest");
        Write(VersionDir, "lib/x.dll/keep.txt", "old-keep");
        var before = Snapshot(VersionDir);
        using var staging = PluginLayerStaging.Create(StagingRoot);
        Write(staging.Directory, "a.dll", "new-a");
        Write(staging.Directory, "b.dll", "new-b");
        Write(staging.Directory, "lib/x.dll", "new-x");
        Write(staging.Directory, "reeve-plugin.json", "new-manifest");

        var promote = () => staging.Promote(VersionDir);

        promote.Should().Throw<Exception>("a file cannot be moved onto a directory of the same name");
        Snapshot(VersionDir).Should().BeEquivalentTo(before);
        Directory.EnumerateDirectories(StagingRoot).Where(d => d.EndsWith(".old")).Should().BeEmpty();
    }

    [Fact]
    public void A_swap_failure_whose_undo_also_fails_reports_both_and_never_swallows_the_second()
    {
        var gone = Path.Combine(StagingRoot, "x.old", "a.dll");
        Directory.CreateDirectory(StagingRoot);

        var undo = () => PluginLayerStaging.Restore(new[] { (Path.Combine(VersionDir, "a.dll"), gone) }, Array.Empty<string>());

        undo.Should().Throw<AggregateException>("an old file that cannot be put back must be reported, not hidden");
    }

    [Fact]
    public void A_same_version_overwrite_leaves_no_empty_directory_of_the_old_layout()
    {
        Write(VersionDir, "old/deep/x.dll", "old");
        Write(VersionDir, "Plugin.dll", "old");
        using var staging = PluginLayerStaging.Create(StagingRoot);
        Write(staging.Directory, "Plugin.dll", "new");

        staging.Promote(VersionDir);

        Directory.EnumerateDirectories(VersionDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public void A_same_version_overwrite_does_not_disturb_a_file_a_loaded_assembly_still_has_open()
    {
        Write(VersionDir, "Plugin.dll", "old");
        using var held = new FileStream(Path.Combine(VersionDir, "Plugin.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var staging = PluginLayerStaging.Create(StagingRoot);
        Write(staging.Directory, "Plugin.dll", "new");

        staging.Promote(VersionDir);

        File.ReadAllText(Path.Combine(VersionDir, "Plugin.dll")).Should().Be("new");
        held.Position = 0;
        new StreamReader(held).ReadToEnd().Should().Be("old", "the unlinked old file stays readable to its holder");
    }

    [Fact]
    public void Disposing_after_a_promotion_does_not_delete_the_version_directory()
    {
        var staging = PluginLayerStaging.Create(StagingRoot);
        Write(staging.Directory, "Plugin.dll", "x");
        staging.Promote(VersionDir);

        staging.Dispose();

        File.Exists(Path.Combine(VersionDir, "Plugin.dll")).Should().BeTrue();
    }

    [Fact]
    public void An_install_root_that_cannot_hold_a_directory_is_refused_by_name()
    {
        var root = Path.Combine(InstallRoot, "not-a-directory");
        Directory.CreateDirectory(InstallRoot);
        File.WriteAllText(root, "x");

        var act = () => PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(new PluginsOptions { CustomPluginsDirectory = root }));

        var refusal = act.Should().Throw<PluginInstallFailedException>().Which;
        refusal.Reason.Should().Be(PluginInstallFailedException.PluginDirectoryNotWritableReason);
        refusal.Message.Should().Contain($"'{root}'");
        refusal.InnerException.Should().BeAssignableTo<IOException>();
    }

    [Fact]
    public void A_staging_directory_a_crash_left_behind_is_swept_by_the_next_install_and_a_recent_one_is_not()
    {
        var stale = Path.Combine(StagingRoot, "stale");
        var recent = Path.Combine(StagingRoot, "recent");
        Write(stale, "Plugin.dll", "x");
        Write(recent, "Plugin.dll", "x");
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-3));
        Directory.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddMinutes(-5));

        using var staging = PluginLayerStaging.Create(StagingRoot);

        Directory.Exists(stale).Should().BeFalse();
        Directory.Exists(recent).Should().BeTrue("another install may be extracting into it right now");
    }

    [Fact]
    public void An_empty_directory_that_cannot_be_removed_after_the_swap_does_not_fail_the_install()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a read-only directory is how this test makes removal fail, and it is POSIX modes");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "a privileged process removes a read-only directory, so removal would not fail");

        Write(VersionDir, "reeve-plugin.json", "{}");
        Directory.CreateDirectory(Path.Combine(VersionDir, "net9.0", "left"));
        using var staging = PluginLayerStaging.Create(StagingRoot);
        Write(staging.Directory, "reeve-plugin.json", "{\"new\":true}");
        Write(staging.Directory, "net10.0/a.dll", "new");
        var locked = Path.Combine(VersionDir, "net9.0");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            staging.Promote(VersionDir);

            File.ReadAllText(Path.Combine(VersionDir, "net10.0", "a.dll")).Should().Be("new");
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
