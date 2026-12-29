using System.IO.Compression;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Builds;

public sealed class PluginBuildsTests
{
    private static async Task<PluginFilesUnreadableException> RefusalOf(StoredBuild stored, PluginBuildRef reference)
    {
        var open = async () => await stored.Builds.OpenAsync(reference, CancellationToken.None);
        return (await open.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
    }

    private static async Task<string> RootOf(StoredBuild stored) =>
        Path.GetDirectoryName((await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None)).Directory)!;

    [Fact]
    public async Task A_build_that_exists_only_in_object_storage_opens_with_its_files_their_digest_and_the_entry_hash()
    {
        await using var stored = new StoredBuild();

        var build = await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None);

        (await File.ReadAllBytesAsync(build.EntryPath)).Should().Equal(stored.EntryBytes);
        build.EntryPath.Should().StartWith(build.Directory);
        build.AssemblySha256.Should().Be(stored.Artifact.AssemblySha256);
        build.Files.Files.Select(file => file.Path).Should().Equal(StoredBuild.Entry, StoredBuild.Dependency);
        build.Files.Digest.Should().Be(PluginBuildDigest.Compute(build.Directory, StoredBuild.Entry).Digest);
    }

    [Fact]
    public async Task An_artifact_that_is_the_entry_assembly_itself_is_opened_as_a_build_of_one_file()
    {
        await using var stored = new StoredBuild();
        var assembly = stored.Artifact with { ArtifactSha256 = stored.Artifact.AssemblySha256 };
        await stored.Store.PutAsync(assembly.ArtifactSha256, stored.EntryBytes);

        var build = await stored.Builds.OpenAsync(assembly, CancellationToken.None);

        build.Files.Files.Should().ContainSingle().Which.Path.Should().Be(StoredBuild.Entry);
    }

    [Fact]
    public async Task A_gzip_compressed_layer_from_the_store_is_opened()
    {
        await using var stored = new StoredBuild();
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
        {
            await gzip.WriteAsync(stored.Layer);
        }

        var layer = compressed.ToArray();
        var artifact = stored.Artifact with { ArtifactSha256 = StoredBuild.Sha256(layer) };
        await stored.Store.PutAsync(artifact.ArtifactSha256, layer);

        var build = await stored.Builds.OpenAsync(artifact, CancellationToken.None);

        build.Files.Files.Select(file => file.Path).Should().Equal(StoredBuild.Entry, StoredBuild.Dependency);
    }

    [Fact]
    public async Task A_store_that_fails_halfway_through_the_copy_leaves_nothing_of_it_in_the_downloaded_build()
    {
        await using var stored = new StoredBuild();
        var assembly = stored.Artifact with { ArtifactSha256 = stored.Artifact.AssemblySha256 };
        stored.Store.WrittenBeforeFailing = new byte[stored.EntryBytes.Length * 2];
        stored.Release.Content = stored.EntryBytes;

        var build = await stored.Builds.OpenAsync(assembly, CancellationToken.None);

        (await File.ReadAllBytesAsync(build.EntryPath)).Should().Equal(stored.EntryBytes);
        stored.Store.WrittenBeforeFailing = null;
        (await stored.Store.GetAsync(assembly.ArtifactSha256)).Should().Equal(stored.EntryBytes);
    }

    [Fact]
    public async Task A_temporary_directory_that_cannot_take_the_artifact_refuses_the_open_and_leaves_the_stored_object_alone()
    {
        await using var stored = new StoredBuild();
        stored.Store.CopyFailure = new PluginFilesUnreadableException("The temporary directory is full.");
        stored.Release.Content = stored.Layer;
        var puts = stored.Store.Puts;

        var refusal = await RefusalOf(stored, stored.Artifact);

        refusal.Message.Should().Contain("The temporary directory is full.");
        stored.Release.Downloads.Should().Be(0);
        stored.Store.Puts.Should().Be(puts);
    }

    [Fact]
    public async Task No_copy_of_the_artifact_is_left_beside_the_builds_after_a_success_or_a_refusal()
    {
        await using var stored = new StoredBuild();
        var root = await RootOf(stored);

        await RefusalOf(stored, stored.Artifact with { AssemblySha256 = new string('b', 64) });

        Directory.GetFiles(root).Should().BeEmpty();
    }

    [Fact]
    public async Task Concurrent_opens_of_one_artifact_unpack_it_once()
    {
        await using var stored = new StoredBuild();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stored.Store.Hold = release.Task;

        var opens = Enumerable.Range(0, 8).Select(_ => stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None).AsTask()).ToList();
        release.SetResult();
        var builds = await Task.WhenAll(opens);

        builds.Select(build => build.Directory).Distinct().Should().ContainSingle();
        stored.Store.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_end_the_unpack_of_the_others()
    {
        await using var stored = new StoredBuild();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stored.Store.Hold = release.Task;
        using var gaveUp = new CancellationTokenSource();
        var first = stored.Builds.OpenAsync(stored.Artifact, gaveUp.Token).AsTask();
        var second = stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None).AsTask();

        await gaveUp.CancelAsync();
        var abandoned = async () => await first;
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();

        (await second).Files.Files.Should().HaveCount(2);
    }

    [Fact]
    public async Task Content_that_does_not_hash_to_its_digest_is_refused_and_leaves_no_directory()
    {
        await using var stored = new StoredBuild();
        var root = await RootOf(stored);
        var before = Directory.GetDirectories(root);
        var other = stored.Artifact with { ArtifactSha256 = new string('a', 64) };
        stored.Store.Corrupted = stored.Layer;
        stored.Release.Content = stored.Layer;

        var refusal = await RefusalOf(stored, other);

        refusal.Message.Should().Contain(StoredBuild.TypeId).And.Contain("Install the plugin again").And.NotContain(root);
        Directory.GetDirectories(root).Should().Equal(before);
        stored.Store.Corrupted = null;
        (await stored.Store.GetAsync(other.ArtifactSha256)).Should().BeNull();
    }

    [Fact]
    public async Task An_entry_assembly_that_is_not_the_one_the_manifest_declares_is_refused_and_leaves_no_directory()
    {
        await using var stored = new StoredBuild();
        var root = await RootOf(stored);
        var before = Directory.GetDirectories(root);

        await RefusalOf(stored, stored.Artifact with { AssemblySha256 = new string('b', 64) });

        Directory.GetDirectories(root).Should().Equal(before);
    }

    [Theory]
    [InlineData("../Acme.dll")]
    [InlineData("/etc/hostname")]
    [InlineData("lib/../../Acme.dll")]
    public async Task An_entry_path_that_leaves_the_build_is_refused_before_anything_is_read(string entry)
    {
        await using var stored = new StoredBuild();

        var refusal = await RefusalOf(stored, stored.Artifact with { EntryRelativePath = entry });

        refusal.Message.Should().Contain("outside the build");
        stored.Store.Reads.Should().Be(0);
    }

    [Fact]
    public async Task An_archive_that_writes_outside_its_directory_or_beyond_the_size_limit_is_refused()
    {
        var entry = (StoredBuild.Entry, "the entry assembly"u8.ToArray());
        await using var escaping = new StoredBuild(files: [entry, ("../../escaped.dll", [1])]);
        await using var oversized = new StoredBuild(maxAssetSizeBytes: 100, files: [entry, ("big.bin", new byte[101])]);

        (await RefusalOf(escaping, escaping.Artifact)).Message.Should().Contain("escapes");
        (await RefusalOf(oversized, oversized.Artifact)).Message.Should().Contain("100 bytes");
    }

    [Fact]
    public async Task A_build_whose_files_were_deleted_is_unpacked_again()
    {
        await using var stored = new StoredBuild();
        var first = await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None);
        File.Delete(Path.Combine(first.Directory, "lib", "Dep.dll"));

        var second = await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None);

        second.Directory.Should().NotBe(first.Directory);
        second.Files.Digest.Should().Be(first.Files.Digest);
        second.Files.Files.Should().OnlyContain(file => File.Exists(file.FullPath));
        Directory.Exists(first.Directory).Should().BeFalse();
    }

    [Fact]
    public async Task An_object_missing_in_storage_is_downloaded_from_the_recorded_release_and_stored()
    {
        await using var stored = new StoredBuild();
        await stored.Store.DeleteAsync(stored.Artifact.ArtifactSha256);
        stored.Release.Content = stored.Layer;

        var build = await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None);

        build.Files.Files.Should().HaveCount(2);
        (await stored.Store.GetAsync(stored.Artifact.ArtifactSha256)).Should().Equal(stored.Layer);
    }

    [Fact]
    public async Task A_build_no_source_had_opens_once_a_source_has_it_again()
    {
        await using var stored = new StoredBuild();
        await stored.Store.DeleteAsync(stored.Artifact.ArtifactSha256);
        (await RefusalOf(stored, stored.Artifact)).Message.Should().Contain("The release is gone.").And.Contain(StoredBuild.TypeId).And.Contain("1.2.0");

        await stored.Store.PutAsync(stored.Artifact.ArtifactSha256, stored.Layer);

        (await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None)).Files.Files.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_build_nobody_opened_for_a_day_is_deleted_when_another_is_unpacked()
    {
        await using var stored = new StoredBuild();
        var unused = await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None);
        var used = await stored.Builds.OpenAsync(stored.Artifact with { Version = "1.2.1" }, CancellationToken.None);
        stored.Time.Advance(PluginBuilds.KeptUnopened);
        await stored.Builds.OpenAsync(stored.Artifact with { Version = "1.2.1" }, CancellationToken.None);
        stored.Time.Advance(TimeSpan.FromMinutes(1));

        await stored.Builds.OpenAsync(stored.Artifact with { Version = "1.2.2" }, CancellationToken.None);

        Directory.Exists(unused.Directory).Should().BeFalse();
        Directory.Exists(used.Directory).Should().BeTrue();
    }
}
