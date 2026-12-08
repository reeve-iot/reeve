using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginPackaging.Tests;

public sealed class PluginBuildDigestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reeve-digest-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public void The_listing_is_the_one_sha256sum_prints_ordered_by_path_bytes()
    {
        var dir = _dir;
        Directory.CreateDirectory(Path.Combine(dir, "b"));
        File.WriteAllText(Path.Combine(dir, "a.dll"), "a");
        File.WriteAllText(Path.Combine(dir, "B.dll"), "B");
        File.WriteAllText(Path.Combine(dir, "b", "c.so"), "c");
        string Line(string content, string path) => $"{Hash(Encoding.UTF8.GetBytes(content))}  {path}\n";
        var expected = Hash(Encoding.UTF8.GetBytes(Line("B", "B.dll") + Line("a", "a.dll") + Line("c", "b/c.so")));

        var listing = PluginBuildDigest.Compute(dir, "a.dll");

        listing.Digest.Should().Be(expected);
        listing.FileCount.Should().Be(3);
        listing.EntryOnly.Should().BeFalse();
    }

    [Fact]
    public void The_digest_of_the_listed_files_is_the_digest_compute_answers()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        Directory.CreateDirectory(Path.Combine(_dir, "runtimes", "linux"));
        File.WriteAllText(Path.Combine(_dir, "a.dll"), "a");
        File.WriteAllText(Path.Combine(_dir, "reeve-plugin.json"), "manifest");
        File.WriteAllText(Path.Combine(_dir, ".artifact-sha256"), "marker");
        File.WriteAllText(Path.Combine(_dir, "sub", "z.txt"), "z");
        File.WriteAllText(Path.Combine(_dir, "sub", "reeve-plugin.json"), "nested manifest");
        File.WriteAllText(Path.Combine(_dir, "runtimes", "linux", ".artifact-sha256"), "nested marker");

        var files = PluginBuildDigest.Files(_dir);
        var digest = PluginBuildDigest.DigestOf(files.Select(file => (Hash(File.ReadAllBytes(file.FullPath)), file.RelativePath)));

        files.Select(file => file.RelativePath).Should().Equal(
            "a.dll", "runtimes/linux/.artifact-sha256", "sub/reeve-plugin.json", "sub/z.txt");
        digest.Should().Be(PluginBuildDigest.Compute(_dir, "a.dll").Digest);
    }

    [Fact]
    public void A_link_in_the_build_is_refused_by_the_listing()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "a.dll"), "a");
        File.CreateSymbolicLink(Path.Combine(_dir, "link.dll"), Path.Combine(_dir, "a.dll"));

        var act = () => PluginBuildDigest.Files(_dir);

        act.Should().Throw<PluginBuildDigestException>().WithMessage("*link.dll*");
    }
}
