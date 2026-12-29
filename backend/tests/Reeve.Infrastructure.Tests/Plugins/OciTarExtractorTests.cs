using System.IO.Compression;
using System.Formats.Tar;
using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class OciTarExtractorTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "oci-tar-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static byte[] BuildTar(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var writer = new TarWriter(ms, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) };
                writer.WriteEntry(entry);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task Extracts_files_and_finds_entrypoint()
    {
        var tar = BuildTar(
            ("Hello.dll", Encoding.UTF8.GetBytes("DLL")),
            ("reeve-plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("lib/Extra.dll", Encoding.UTF8.GetBytes("X")));

        var found = await OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "Hello.dll"), 1_000_000);

        found.Should().BeTrue();
        File.Exists(Path.Combine(dir, "Hello.dll")).Should().BeTrue();
        File.Exists(Path.Combine(dir, "lib", "Extra.dll")).Should().BeTrue();
    }

    [Fact]
    public async Task Flat_entry_is_found_by_basename_when_the_layer_nests_it()
    {
        var tar = BuildTar(("package/Hello.dll", Encoding.UTF8.GetBytes("DLL")));

        var found = await OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "Hello.dll"), 1_000_000);

        found.Should().BeTrue();
        File.Exists(Path.Combine(dir, "package", "Hello.dll")).Should().BeTrue();
    }

    [Fact]
    public async Task Build_entries_are_all_required_at_their_exact_layer_paths()
    {
        var tar = BuildTar(
            ("net10.0/Hello.dll", Encoding.UTF8.GetBytes("A")),
            ("net11.0/Hello.dll", Encoding.UTF8.GetBytes("B")),
            ("reeve-plugin.json", Encoding.UTF8.GetBytes("{}")));

        var found = await OciTarExtractor.ExtractAsync(tar, dir, ["net10.0/Hello.dll", "net11.0/Hello.dll"], 1_000_000);

        found.Should().BeTrue();
        File.ReadAllText(Path.Combine(dir, "net11.0", "Hello.dll")).Should().Be("B");
    }

    [Fact]
    public async Task A_missing_build_entry_is_reported_missing_even_when_another_directory_holds_the_same_file_name()
    {
        var tar = BuildTar(
            ("net10.0/Hello.dll", Encoding.UTF8.GetBytes("A")),
            ("elsewhere/net11.0/Hello.dll", Encoding.UTF8.GetBytes("B")));

        var found = await OciTarExtractor.ExtractAsync(tar, dir, ["net10.0/Hello.dll", "net11.0/Hello.dll"], 1_000_000);

        found.Should().BeFalse("a list is checked per build, never by file name alone");
    }

    [Fact]
    public async Task Build_entries_that_escape_the_extraction_root_or_are_absent_are_refused()
    {
        var tar = BuildTar(("net10.0/Hello.dll", Encoding.UTF8.GetBytes("A")));

        var escape = () => OciTarExtractor.ExtractAsync(tar, dir, ["../Hello.dll"], 1_000_000);
        var none = () => OciTarExtractor.ExtractAsync(tar, dir, Array.Empty<string>(), 1_000_000);

        await escape.Should().ThrowAsync<OciTarExtractionException>();
        await none.Should().ThrowAsync<OciTarExtractionException>();
    }

    [Fact]
    public async Task Empty_entry_path_is_refused_with_extraction_diagnostic()
    {
        var act = () => OciTarExtractor.ExtractAsync(BuildTar(), dir, "", 1_000_000);

        await act.Should().ThrowAsync<OciTarExtractionException>();
    }

    [Fact]
    public async Task Unpacks_a_gzip_archive_from_a_stream_and_leaves_the_stream_open()
    {
        using var archive = new MemoryStream();
        await using (var gzip = new GZipStream(archive, CompressionMode.Compress, leaveOpen: true))
        {
            await gzip.WriteAsync(BuildTar(("Hello.dll", Encoding.UTF8.GetBytes("DLL"))));
        }

        archive.Position = 0;

        var found = await OciTarExtractor.ExtractAsync(archive, dir, Path.Combine(dir, "Hello.dll"), 1_000_000);

        found.Should().BeTrue();
        (await File.ReadAllTextAsync(Path.Combine(dir, "Hello.dll"))).Should().Be("DLL");
        archive.CanRead.Should().BeTrue();
    }

    [Fact]
    public async Task Skips_pdb_debug_symbols()
    {
        var tar = BuildTar(
            ("Hello.dll", Encoding.UTF8.GetBytes("DLL")),
            ("Hello.pdb", Encoding.UTF8.GetBytes("PDB")),
            ("lib/Extra.PDB", Encoding.UTF8.GetBytes("PDB2")));

        var found = await OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "Hello.dll"), 1_000_000);

        found.Should().BeTrue();
        File.Exists(Path.Combine(dir, "Hello.dll")).Should().BeTrue();
        File.Exists(Path.Combine(dir, "Hello.pdb")).Should().BeFalse();
        File.Exists(Path.Combine(dir, "lib", "Extra.PDB")).Should().BeFalse();
    }

    [Fact]
    public async Task Overwrites_a_dll_still_held_open_by_a_reader()
    {
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, "Hello.dll");
        await File.WriteAllTextAsync(dll, "OLD");

        using var holder = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read);

        var tar = BuildTar(("Hello.dll", Encoding.UTF8.GetBytes("NEW")));

        var act = () => OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "Hello.dll"), 1_000_000);

        await act.Should().NotThrowAsync();
        (await File.ReadAllTextAsync(dll)).Should().Be("NEW");
    }

    [Fact]
    public async Task Flat_entry_accepts_a_same_basename_at_another_archive_path()
    {
        var tar = BuildTar(("nested/Hello.dll", Encoding.UTF8.GetBytes("DLL")));
        var found = await OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "Hello.dll"), 1_000_000);
        found.Should().BeTrue();
        File.Exists(Path.Combine(dir, "nested", "Hello.dll")).Should().BeTrue();
    }

    [Fact]
    public async Task Reports_missing_entrypoint()
    {
        var tar = BuildTar(("Other.dll", Encoding.UTF8.GetBytes("DLL")));
        var found = await OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "Hello.dll"), 1_000_000);
        found.Should().BeFalse();
    }

    [Fact]
    public async Task Rejects_path_traversal_entry()
    {
        var tar = BuildTar(("../escape.dll", Encoding.UTF8.GetBytes("EVIL")));

        var act = () => OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "escape.dll"), 1_000_000);

        await act.Should().ThrowAsync<OciTarExtractionException>().WithMessage("*escapes*");
        File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "escape.dll")).Should().BeFalse();
    }

    [Fact]
    public async Task Enforces_size_cap()
    {
        var tar = BuildTar(("big.dll", new byte[2048]));
        var act = () => OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "big.dll"), maxBytes: 1024);
        await act.Should().ThrowAsync<OciTarExtractionException>().WithMessage("*exceeds*");
    }

    [Fact]
    public async Task Enforces_size_cap_on_cumulative_written_bytes_across_entries()
    {
        var tar = BuildTar(("a.dll", new byte[600]), ("b.dll", new byte[600]));
        var act = () => OciTarExtractor.ExtractAsync(tar, dir, Path.Combine(dir, "a.dll"), maxBytes: 1000);
        await act.Should().ThrowAsync<OciTarExtractionException>().WithMessage("*exceeds*");
    }

    [Fact]
    public async Task ExtractToMemory_enforces_size_cap()
    {
        var tar = BuildTar(("big.js", new byte[2048]));
        var act = () => OciTarExtractor.ExtractToMemoryAsync(tar, maxBytes: 1024);
        await act.Should().ThrowAsync<OciTarExtractionException>().WithMessage("*exceeds*");
    }
}
