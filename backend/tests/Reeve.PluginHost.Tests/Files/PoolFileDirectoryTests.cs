using System.Runtime.Versioning;
using AwesomeAssertions;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Xunit;

namespace Reeve.PluginHost.Tests.Files;

public sealed class PoolFileDirectoryTests
{
    [Fact]
    public void The_directory_is_emptied_and_nothing_beside_it_is_touched()
    {
        using var root = new FilesTestDirectory();
        var directory = PoolFileDirectory.Resolve("garage", root.Root);
        Directory.CreateDirectory(Path.Combine(directory.Path, "old", "deep"));
        File.WriteAllText(Path.Combine(directory.Path, "old", "deep", "left.dll"), "left");
        Directory.CreateDirectory(root.Combine("reeve-pool-files", "other-pool"));
        File.WriteAllText(root.Combine("reeve-pool-files", "other-pool", "kept.dll"), "kept");
        File.WriteAllText(root.Combine("reeve-pool-files", "beside.txt"), "kept");
        Directory.CreateDirectory(root.Combine("sibling"));
        File.WriteAllText(root.Combine("sibling", "kept.txt"), "kept");
        File.WriteAllText(root.Combine("beside.txt"), "kept");

        directory.Prepare();

        Directory.Exists(directory.Path).Should().BeTrue();
        Directory.EnumerateFileSystemEntries(directory.Path).Should().BeEmpty();
        File.Exists(root.Combine("reeve-pool-files", "other-pool", "kept.dll")).Should().BeTrue();
        File.Exists(root.Combine("reeve-pool-files", "beside.txt")).Should().BeTrue();
        File.Exists(root.Combine("sibling", "kept.txt")).Should().BeTrue();
        File.Exists(root.Combine("beside.txt")).Should().BeTrue();
    }

    [Fact]
    public void A_directory_that_does_not_exist_is_created_with_its_parents()
    {
        using var root = new FilesTestDirectory();
        var directory = PoolFileDirectory.Resolve("garage", root.Combine("not", "yet"));

        directory.Prepare();

        Directory.Exists(root.Combine("not", "yet", "reeve-pool-files", "garage")).Should().BeTrue();
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void The_directory_is_created_for_the_owner_only_where_the_platform_has_file_modes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no Unix file modes.");
        using var root = new FilesTestDirectory();
        var directory = PoolFileDirectory.Resolve("garage", root.Root);

        directory.Prepare();

        File.GetUnixFileMode(directory.Path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_base_that_cannot_be_traversed_is_refused_with_the_name_of_the_directory()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "an untraversable base is made with POSIX modes");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "a privileged process traverses any directory");
        using var root = new FilesTestDirectory();
        var sealedBase = root.Combine("sealed");
        Directory.CreateDirectory(sealedBase);
        var directory = PoolFileDirectory.Resolve("garage", sealedBase);
        File.SetUnixFileMode(sealedBase, UnixFileMode.None);

        Exception? refusal;
        try
        {
            refusal = Record.Exception(directory.Prepare);
        }
        finally
        {
            File.SetUnixFileMode(sealedBase, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        refusal.Should().BeOfType<PoolFileDirectoryException>().Which.Message.Should().Contain(directory.Path);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void What_a_plugin_has_locked_is_deleted_all_the_same()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a locked directory is made with POSIX modes");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "a privileged process writes to any directory");
        using var root = new FilesTestDirectory();
        var directory = PoolFileDirectory.Resolve("garage", root.Root);
        var kept = root.Combine("kept");
        Directory.CreateDirectory(kept);
        File.SetUnixFileMode(kept, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        foreach (var left in new[] { Path.Combine(directory.PluginHomes, "old"), Path.Combine(directory.Path, "build") })
        {
            Directory.CreateDirectory(Path.Combine(left, "deep", "deeper"));
            File.WriteAllText(Path.Combine(left, "deep", "deeper", "file"), "left");
            Directory.CreateSymbolicLink(Path.Combine(left, "link"), kept);
            File.SetUnixFileMode(Path.Combine(left, "deep", "deeper"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            File.SetUnixFileMode(Path.Combine(left, "deep"), UnixFileMode.None);
        }

        directory.Prepare().Should().BeNull();

        Directory.EnumerateFileSystemEntries(directory.PluginHomes).Should().BeEmpty();
        Directory.EnumerateFileSystemEntries(directory.Path).Should().BeEmpty();
        File.GetUnixFileMode(kept).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    [Fact]
    public void Plugin_directories_that_cannot_be_emptied_are_named_and_left_for_fresh_ones()
    {
        using var root = new FilesTestDirectory();
        var directory = PoolFileDirectory.Resolve("garage", root.Root);
        var homes = directory.PluginHomes;
        File.WriteAllText(homes, "a file where the directory belongs");
        try
        {
            var left = directory.Prepare();

            left.Should().Contain(homes);
            directory.PluginHomes.Should().NotBe(homes);
            Directory.EnumerateFileSystemEntries(directory.PluginHomes).Should().BeEmpty();
        }
        finally
        {
            File.Delete(homes);
        }
    }

    [Fact]
    public void A_directory_that_is_a_link_is_refused_and_its_target_is_kept()
    {
        using var root = new FilesTestDirectory();
        var target = root.Combine("target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "kept.txt"), "kept");
        var directory = PoolFileDirectory.Resolve("garage", root.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(directory.Path)!);
        Directory.CreateSymbolicLink(directory.Path, target);

        var refusal = Record.Exception(directory.Prepare);

        refusal.Should().BeOfType<PoolFileDirectoryException>().Which.Message.Should().Contain(directory.Path);
        File.ReadAllText(Path.Combine(target, "kept.txt")).Should().Be("kept");
    }

    [Fact]
    public void A_folder_of_the_pool_directories_that_is_a_link_is_refused_and_its_target_is_kept()
    {
        using var root = new FilesTestDirectory();
        var target = root.Combine("target");
        Directory.CreateDirectory(Path.Combine(target, "garage"));
        File.WriteAllText(Path.Combine(target, "garage", "kept.txt"), "kept");
        Directory.CreateSymbolicLink(root.Combine("reeve-pool-files"), target);
        var directory = PoolFileDirectory.Resolve("garage", root.Root);

        var refusal = Record.Exception(directory.Prepare);

        refusal.Should().BeOfType<PoolFileDirectoryException>().Which.Message.Should().Contain(directory.Path);
        File.ReadAllText(Path.Combine(target, "garage", "kept.txt")).Should().Be("kept");
    }

    [Fact]
    public void A_directory_that_cannot_be_created_is_refused_with_its_name()
    {
        using var root = new FilesTestDirectory();
        File.WriteAllText(root.Combine("reeve-pool-files"), "a file where the folder belongs");
        var directory = PoolFileDirectory.Resolve("garage", root.Root);

        var refusal = Record.Exception(directory.Prepare);

        refusal.Should().BeOfType<PoolFileDirectoryException>().Which.Message.Should().Contain(directory.Path);
    }

    [Fact]
    public void A_relative_value_is_a_configuration_error()
    {
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.UrlVariable] = "ws://backend.example:8080",
            [PoolConnectSettings.TokenVariable] = "token-value",
            [PoolConnectSettings.FilesDirectoryVariable] = "relative/files",
            [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
            [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
            [PoolHealthSettings.PortVariable] = "8080",
        };

        var read = PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out var error);

        read.Should().BeFalse();
        settings.Should().BeNull();
        error.Should().Contain(PoolConnectSettings.FilesDirectoryVariable).And.NotContain("token-value");
    }

    [Fact]
    public void An_absolute_value_is_the_base_of_the_directory()
    {
        using var root = new FilesTestDirectory();
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.UrlVariable] = "ws://backend.example:8080",
            [PoolConnectSettings.TokenVariable] = "token-value",
            [PoolConnectSettings.FilesDirectoryVariable] = root.Root,
            [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
            [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
            [PoolHealthSettings.PortVariable] = "8080",
        };

        PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out var error).Should().BeTrue(error);

        settings!.FilesDirectory.Path.Should().Be(Path.Combine(root.Root, "reeve-pool-files", "garage"));
    }
}
