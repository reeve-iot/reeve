using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

public sealed class PluginBuildFilesTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("plugin-build-files-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Sha256Of(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string DigestOfList(IReadOnlyList<PluginBuildFile> files) =>
        PluginBuildFiles.DigestOf(files.Select(file => (Sha256Of(file.FullPath), file.RelativePath)));

    [Fact]
    public void The_digest_and_the_count_of_the_hosts_list_are_those_the_package_computes_for_the_same_directory()
    {
        Write("Entry.dll", "entry");
        Write("a.dll", "a");
        Write("B.dll", "B");
        Write("sub/z.txt", "z");
        Write("sub/reeve-plugin.json", "nested manifest");
        Write("runtimes/linux/.artifact-sha256", "nested marker");
        Write(".hidden", "hidden");
        Write("\U0001F600.txt", "above the basic plane");
        Write("�.txt", "replacement");
        Write("reeve-plugin.json", "manifest");
        Write(".artifact-sha256", "marker");

        var files = PluginBuildFiles.Of(directory);
        var package = PluginBuildDigest.Compute(directory, "Entry.dll");

        files.Select(file => file.RelativePath).Should().Equal(
            ".hidden", "B.dll", "Entry.dll", "a.dll", "runtimes/linux/.artifact-sha256", "sub/reeve-plugin.json", "sub/z.txt", "�.txt", "\U0001F600.txt");
        files.Should().HaveCount(package.FileCount);
        DigestOfList(files).Should().Be(package.Digest);
    }

    [Fact]
    public void A_build_that_holds_its_entry_alone_is_listed_as_that_one_file_with_the_digest_the_package_computes()
    {
        Write("Entry.dll", "entry");
        Write("reeve-plugin.json", "manifest");
        Write(".artifact-sha256", "marker");

        var files = PluginBuildFiles.Of(directory);
        var package = PluginBuildDigest.Compute(directory, "Entry.dll");

        package.EntryOnly.Should().BeTrue();
        files.Select(file => file.RelativePath).Should().Equal("Entry.dll");
        files.Should().HaveCount(package.FileCount);
        DigestOfList(files).Should().Be(package.Digest);
        package.Digest.Should().NotBe(Sha256Of(Path.Combine(directory, "Entry.dll")));
    }

    [Fact]
    public void A_link_in_the_build_is_refused_as_the_package_refuses_it()
    {
        var entry = Write("Entry.dll", "entry");
        File.CreateSymbolicLink(Path.Combine(directory, "link.dll"), entry);

        var host = () => PluginBuildFiles.Of(directory);
        var package = () => PluginBuildDigest.Compute(directory, "Entry.dll");

        var refused = host.Should().Throw<PluginBuildDigestException>().WithMessage("*link.dll*").Which;
        package.Should().Throw<PluginBuildDigestException>().Which.Message.Should().Be(refused.Message);
    }

    [Fact]
    public void A_link_to_a_directory_is_refused_as_the_package_refuses_it()
    {
        Write("Entry.dll", "entry");
        Directory.CreateDirectory(Path.Combine(directory, "real"));
        Directory.CreateSymbolicLink(Path.Combine(directory, "alias"), Path.Combine(directory, "real"));

        var host = () => PluginBuildFiles.Of(directory);
        var package = () => PluginBuildDigest.Compute(directory, "Entry.dll");

        var refused = host.Should().Throw<PluginBuildDigestException>().WithMessage("*alias*").Which;
        package.Should().Throw<PluginBuildDigestException>().Which.Message.Should().Be(refused.Message);
    }

    [Theory]
    [InlineData("back\\slash.dll")]
    [InlineData("line\nfeed.dll")]
    [InlineData("carriage\rreturn.dll")]
    public void A_path_that_cannot_be_listed_unambiguously_is_refused_as_the_package_refuses_it(string name)
    {
        Write("Entry.dll", "entry");
        File.WriteAllText(Path.Combine(directory, name), "x");

        var host = () => PluginBuildFiles.Of(directory);
        var package = () => PluginBuildDigest.Compute(directory, "Entry.dll");

        var refused = host.Should().Throw<PluginBuildDigestException>().WithMessage("*cannot be listed unambiguously*").Which;
        package.Should().Throw<PluginBuildDigestException>().Which.Message.Should().Be(refused.Message);
    }
}
