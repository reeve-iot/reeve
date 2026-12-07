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
}
