using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginManifestCacheTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "reeve-manifest-cache-" + Guid.NewGuid().ToString("N"));

    private readonly List<string> reads = [];
    private readonly AdvanceableClock clock = new(new DateTimeOffset(2026, 9, 21, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void Passes_over_a_root_that_has_held_still_enumerate_once_and_parse_once()
    {
        WriteManifest("acme.zwave", "1.0.0");
        var enumerations = 0;
        var cache = new InstalledPluginManifestCache(
            directory =>
            {
                reads.Add(directory);
                return InstalledPluginManifest.TryRead(directory);
            },
            path =>
            {
                enumerations++;
                return InstalledPluginManifestCache.Walk(path, afterListing: null);
            },
            clock);

        Settle(cache);
        enumerations = 0;

        cache.ScanInstallRoot(root).Should().ContainSingle();
        cache.ScanInstallRoot(root).Should().ContainSingle();

        enumerations.Should().Be(0, "the stamps have held still for the window, so no pass lists the tree again");
        reads.Should().ContainSingle("the one manifest was parsed on the first pass and never again");
    }

    [Fact]
    public void A_root_seen_for_less_than_the_settle_window_is_listed_again_on_the_next_pass()
    {
        WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var cache = Cache();
        cache.ScanInstallRoot(root).Should().ContainSingle();

        WriteManifest("acme.zigbee", "1.0.0");
        PinDirectoryStamps();

        cache.ScanInstallRoot(root).Should().HaveCount(2, "the stamps say nothing changed, but they are too young to trust");
    }

    [Fact]
    public void A_root_that_has_held_still_for_the_settle_window_is_trusted_on_its_stamps()
    {
        WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var cache = Cache();
        Settle(cache);

        WriteManifest("acme.zigbee", "1.0.0");
        PinDirectoryStamps();

        cache.ScanInstallRoot(root).Should().ContainSingle("a settled stamp that has not moved is the whole of the check");
    }

    [Fact]
    public void A_folder_created_while_the_tree_is_being_walked_is_seen_on_the_next_pass()
    {
        WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var created = false;
        var cache = new InstalledPluginManifestCache(
            InstalledPluginManifest.TryRead,
            path => InstalledPluginManifestCache.Walk(path, listed =>
            {
                if (created || listed != root)
                    return;
                created = true;
                WriteManifest("acme.zigbee", "1.0.0");
            }),
            clock,
            TimeSpan.Zero);

        cache.ScanInstallRoot(root).Should().ContainSingle("the folder appeared after the root was listed");

        cache.ScanInstallRoot(root).Should().HaveCount(2);
    }

    [Fact]
    public void A_folder_deleted_while_the_tree_is_being_walked_is_dropped_on_the_next_pass()
    {
        var directory = WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var deleted = false;
        var cache = new InstalledPluginManifestCache(
            InstalledPluginManifest.TryRead,
            path => InstalledPluginManifestCache.Walk(path, listed =>
            {
                if (deleted || listed != directory)
                    return;
                deleted = true;
                Directory.Delete(directory, recursive: true);
            }),
            clock,
            TimeSpan.Zero);
        var invalid = new List<string>();

        cache.ScanInstallRoot(root);

        cache.ScanInstallRoot(root, invalid.Add).Should().BeEmpty();
        invalid.Should().BeEmpty("a folder that is gone is not an unreadable manifest");
    }

    [Fact]
    public void A_change_seen_on_a_pass_restarts_the_settle_window()
    {
        WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var cache = Cache();
        Settle(cache);

        WriteManifest("acme.zigbee", "1.0.0");
        cache.ScanInstallRoot(root).Should().HaveCount(2);
        var seen = Directory.GetLastWriteTimeUtc(root);

        WriteManifest("acme.matter", "1.0.0");
        Directory.SetLastWriteTimeUtc(root, seen);

        cache.ScanInstallRoot(root).Should().HaveCount(3, "the stamps were put back, but the change just seen means they are too young to trust");
    }

    [Fact]
    public void The_settle_age_is_measured_from_the_start_of_the_walk_not_its_end()
    {
        WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var enumerations = 0;
        var cache = new InstalledPluginManifestCache(
            InstalledPluginManifest.TryRead,
            path =>
            {
                enumerations++;
                var walked = InstalledPluginManifestCache.Walk(path, afterListing: null);
                clock.Advance(TimeSpan.FromSeconds(3));
                return walked;
            },
            clock,
            TimeSpan.FromSeconds(2));

        cache.ScanInstallRoot(root);
        cache.ScanInstallRoot(root);
        cache.ScanInstallRoot(root);

        enumerations.Should().Be(3, "the second walk started the moment the first ended, so it had seen nothing hold still");
        cache.ScanInstallRoot(root);
        enumerations.Should().Be(3, "the third walk started a full window after the first ended");
    }

    [Fact]
    public void A_wall_clock_step_does_not_move_the_settle_window()
    {
        WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var cache = Cache();
        cache.ScanInstallRoot(root);
        clock.Advance(TimeSpan.FromSeconds(5));
        clock.StepWallClock(TimeSpan.FromHours(-1));
        cache.ScanInstallRoot(root);

        WriteManifest("acme.zigbee", "1.0.0");
        PinDirectoryStamps();

        cache.ScanInstallRoot(root).Should().ContainSingle("five seconds of process time passed, whatever the wall clock said");
    }

    [Fact]
    public void A_forward_wall_clock_step_does_not_settle_a_young_root()
    {
        WriteManifest("acme.zwave", "1.0.0");
        PinDirectoryStamps();
        var cache = Cache();
        cache.ScanInstallRoot(root);
        clock.StepWallClock(TimeSpan.FromHours(1));
        cache.ScanInstallRoot(root);

        WriteManifest("acme.zigbee", "1.0.0");
        PinDirectoryStamps();

        cache.ScanInstallRoot(root).Should().HaveCount(2, "no process time passed, so the stamps are still too young");
    }

    [Fact]
    public void A_folder_that_cannot_be_stat_ed_does_not_fail_the_pass_and_is_listed_again()
    {
        var broken = WriteManifest("acme.zwave", "1.0.0");
        WriteManifest("acme.zigbee", "1.0.0");
        var failing = true;
        var cache = new InstalledPluginManifestCache(
            InstalledPluginManifest.TryRead,
            path => InstalledPluginManifestCache.Walk(path, afterListing: null, stat: directory =>
                failing && directory == broken ? throw new IOException("stale handle") : Directory.GetLastWriteTimeUtc(directory)),
            clock,
            TimeSpan.Zero);

        cache.ScanInstallRoot(root).Should().ContainSingle("the other folder is still served");

        failing = false;

        cache.ScanInstallRoot(root).Should().HaveCount(2, "the folder that failed its stat reads as changed");
    }

    [Fact]
    public void A_failed_listing_is_retried_and_warned_once_while_it_keeps_failing()
    {
        WriteManifest("acme.zwave", "1.0.0");
        var logger = new RecordingLogger<InstalledPluginManifestCache>();
        var failures = 0;
        var listings = 0;

        var cache = new InstalledPluginManifestCache(
            InstalledPluginManifest.TryRead, null, clock, TimeSpan.Zero, logger, ListManifests);

        IEnumerable<string> ListManifests(string directory)
        {
            if (directory == root)
            {
                listings++;
                if (failures < 2)
                {
                    failures++;
                    throw new IOException("listing unavailable");
                }
            }

            return Directory.EnumerateFiles(directory, InstalledPluginManifest.FileName);
        }

        cache.ScanInstallRoot(root).Should().BeEmpty();
        cache.ScanInstallRoot(root).Should().BeEmpty();
        listings.Should().Be(2, "the unreadable listing must be attempted again on the next pass");
        logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Should().ContainSingle();
    }

    [Fact]
    public void A_manifest_written_into_an_existing_empty_version_folder_is_seen_on_the_next_pass()
    {
        var versionDirectory = Path.Combine(root, "repo-1", "1.0.0");
        Directory.CreateDirectory(versionDirectory);
        PinDirectoryStamps();
        var cache = Cache();
        Settle(cache);
        cache.ScanInstallRoot(root).Should().BeEmpty();

        RewriteManifest(versionDirectory, "acme.zwave", "1.0.0", marker: false, writtenAt: FileTime);

        cache.ScanInstallRoot(root).Should().ContainSingle("the version folder's own stamp moved, the root's and parent's did not");
    }

    [Fact]
    public void A_structural_change_keeps_the_parse_of_every_manifest_that_did_not_change()
    {
        WriteManifest("acme.zwave", "1.0.0");
        var cache = Cache();
        Settle(cache);
        reads.Clear();

        WriteManifest("acme.zigbee", "1.0.0");

        cache.ScanInstallRoot(root).Should().HaveCount(2);
        reads.Should().ContainSingle("only the new manifest is parsed; the other one's stamp is unchanged");
    }

    [Fact]
    public void A_symlinked_directory_is_not_walked()
    {
        WriteManifest("acme.zwave", "1.0.0");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "loop"), root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        InstalledPluginManifestCache.Walk(root, afterListing: null).ManifestPaths.Should().ContainSingle();
    }

    [Fact]
    public void A_scan_of_a_root_whose_files_have_not_changed_reads_nothing_off_disk()
    {
        WriteManifest("acme.zwave", "1.0.0");
        var cache = Cache();
        Settle(cache);
        reads.Clear();

        cache.ScanInstallRoot(root).Should().ContainSingle();

        reads.Should().BeEmpty("nothing on disk changed, and the stamps have held still");
    }

    [Fact]
    public void Two_spellings_of_one_root_share_one_parse()
    {
        WriteManifest("acme.zwave", "1.0.0");
        var cache = Cache();
        var respelled = root + Path.DirectorySeparatorChar;

        cache.ScanInstallRoot(root).Should().ContainSingle();
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.ScanInstallRoot(respelled).Should().ContainSingle();
        reads.Clear();

        cache.ScanInstallRoot(root).Should().ContainSingle();
        cache.ScanInstallRoot(respelled).Should().ContainSingle();

        reads.Should().BeEmpty("both spellings are answered from the same remembered parse");
    }

    [Fact]
    public void A_manifest_rewritten_at_the_same_length_is_read_again()
    {
        var directory = WriteManifest("acme.zwave", "1.0.0", marker: false);
        var cache = Cache();
        Settle(cache);
        reads.Clear();

        RewriteManifest(directory, "acme.zwave", "1.0.0", marker: true, writtenAt: FileTime.AddSeconds(30));

        var scanned = cache.ScanInstallRoot(root);

        reads.Should().ContainSingle("the file changed under the cache");
        HasMarker(scanned).Should().BeTrue("the rewritten declaration is what the caller must be served");
    }

    [Fact]
    public void A_manifest_rewritten_at_the_same_timestamp_and_a_new_length_is_read_again()
    {
        var directory = WriteManifest("acme.zwave", "1.0.0", marker: false);
        var cache = Cache();
        Settle(cache);
        reads.Clear();

        RewriteManifest(directory, "acme.zwave", "1.0.0", marker: true, writtenAt: FileTime, pad: true);

        var scanned = cache.ScanInstallRoot(root);

        reads.Should().ContainSingle();
        HasMarker(scanned).Should().BeTrue();
    }

    [Fact]
    public void A_directory_that_appears_after_the_first_scan_is_scanned()
    {
        WriteManifest("acme.zwave", "1.0.0");
        var cache = Cache();
        Settle(cache);

        WriteManifest("acme.zigbee", "1.0.0");

        cache.ScanInstallRoot(root).Should().HaveCount(2);
    }

    [Fact]
    public void A_directory_that_disappears_after_the_first_scan_is_dropped()
    {
        var directory = WriteManifest("acme.zwave", "1.0.0");
        var cache = Cache();
        Settle(cache);

        Directory.Delete(directory, recursive: true);

        cache.ScanInstallRoot(root).Should().BeEmpty();
    }

    [Fact]
    public void A_timestamp_in_the_future_does_not_stop_the_cache_engaging()
    {
        var directory = Path.Combine(root, "acme.zwave-1.0.0");
        Directory.CreateDirectory(directory);
        RewriteManifest(directory, "acme.zwave", "1.0.0", marker: false, writtenAt: FileTime.AddHours(1));
        var cache = Cache();
        Settle(cache);
        reads.Clear();

        cache.ScanInstallRoot(root).Should().ContainSingle();

        reads.Should().BeEmpty();
    }

    [Fact]
    public void An_invalidation_makes_the_next_scan_read_again()
    {
        WriteManifest("acme.zwave", "1.0.0");
        var cache = Cache();
        Settle(cache);
        reads.Clear();

        cache.Invalidate();

        cache.ScanInstallRoot(root).Should().ContainSingle();
        reads.Should().ContainSingle();
    }

    [Fact]
    public void A_manifest_that_fails_to_read_is_reported_on_every_scan_and_read_once()
    {
        var directory = Path.Combine(root, "broken");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, InstalledPluginManifest.FileName);
        File.WriteAllText(path, "{not json");
        File.SetLastWriteTimeUtc(path, FileTime.UtcDateTime);
        var cache = Cache();

        var settling = new List<string>();
        var later = new List<string>();
        cache.ScanInstallRoot(root, settling.Add).Should().BeEmpty();
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.ScanInstallRoot(root, settling.Add).Should().BeEmpty();
        reads.Clear();

        cache.ScanInstallRoot(root, later.Add).Should().BeEmpty();

        later.Should().ContainSingle("the caller logs this, and a cache must not silence it");
        reads.Should().BeEmpty();
    }

    [Fact]
    public void A_scan_of_one_root_does_not_forget_another_roots_files()
    {
        var second = Path.Combine(root, "..", "reeve-manifest-cache-second-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(second);
        try
        {
            WriteManifest("acme.zwave", "1.0.0");
            WriteManifest("acme.zwave", "2.0.0");
            var directory = Path.Combine(second, "acme.zigbee-1.0.0");
            Directory.CreateDirectory(directory);
            RewriteManifest(directory, "acme.zigbee", "1.0.0", marker: false, writtenAt: FileTime);

            var cache = Cache();
            foreach (var pass in Enumerable.Range(0, 2))
            {
                cache.ScanInstallRoot(root);
                cache.ScanInstallRoot(second);
                clock.Advance(TimeSpan.FromSeconds(5));
            }

            reads.Clear();
            cache.ScanInstallRoot(root).Should().HaveCount(2);
            cache.ScanInstallRoot(second).Should().ContainSingle();

            reads.Should().BeEmpty("neither root's scan may evict the other's entries");
        }
        finally
        {
            Directory.Delete(second, recursive: true);
        }
    }

    [Fact]
    public void A_root_that_does_not_exist_scans_as_empty()
        => Cache().ScanInstallRoot(Path.Combine(root, "absent")).Should().BeEmpty();

    [Fact]
    public void An_empty_root_scans_as_empty_rather_than_throwing()
        => Cache().Invoking(cache => cache.ScanInstallRoot(string.Empty)).Should().NotThrow();

    private static readonly DateTimeOffset FileTime = new(2026, 9, 21, 11, 0, 0, TimeSpan.Zero);

    private InstalledPluginManifestCache Cache()
        => new(
            directory =>
            {
                reads.Add(directory);
                return InstalledPluginManifest.TryRead(directory);
            },
            clock);

    private void Settle(InstalledPluginManifestCache cache)
    {
        cache.ScanInstallRoot(root);
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.ScanInstallRoot(root);
    }

    private void PinDirectoryStamps()
    {
        foreach (var directory in Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Prepend(root))
            Directory.SetLastWriteTimeUtc(directory, FileTime.UtcDateTime);
    }

    private static bool HasMarker(IReadOnlyList<InstalledPluginManifest> manifests)
        => manifests.Any(manifest => manifest.Deployment?.Workloads
            .Any(workload => workload.Parameters.Any(parameter => parameter.Name == "markerParam")) == true);

    private string WriteManifest(string pluginTypeId, string version, bool marker = false)
    {
        var directory = Path.Combine(root, pluginTypeId + "-" + version);
        Directory.CreateDirectory(directory);
        RewriteManifest(directory, pluginTypeId, version, marker, writtenAt: FileTime);
        return directory;
    }

    private static void RewriteManifest(
        string directory, string pluginTypeId, string version, bool marker, DateTimeOffset writtenAt, bool pad = false)
    {
        var path = Path.Combine(directory, InstalledPluginManifest.FileName);
        File.WriteAllText(path, ManifestJson(pluginTypeId, version, marker, pad));
        File.SetLastWriteTimeUtc(path, writtenAt.UtcDateTime);
    }

    private static string ManifestJson(string pluginTypeId, string version, bool marker, bool pad)
    {
        var json = JsonSerializer.Serialize(new
        {
            pluginTypeId,
            dllAssetName = "Acme.Plugin.dll",
            version,
            deployment = new
            {
                schemaVersion = 1,
                workloads = new[]
                {
                    new
                    {
                        id = "adapter",
                        displayName = "Adapter",
                        image = new
                        {
                            @ref = "registry.example.com/reeve/adapter",
                            digest = "sha256:3333333333333333333333333333333333333333333333333333333333333333",
                            platforms = new[] { "linux/amd64" },
                        },
                        kind = "single-node",
                        health = new { mode = "adapter-session", heartbeatSeconds = 30 },
                        extensions = new { reeve = new { protocol = new { version = "1", minSupported = "1" } } },
                        parameters = new[]
                        {
                            new { name = marker ? "markerParam" : "plainxParam", type = "text", displayName = "P" },
                        },
                    },
                },
            },
        });

        return pad ? json + "          " : json;
    }
}
