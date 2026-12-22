using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLayerStagingTests
{
    [Fact]
    public void Two_stagings_of_one_plugin_do_not_share_a_directory()
    {
        using var first = new PluginLayerStaging();
        using var second = new PluginLayerStaging();

        File.WriteAllText(Path.Combine(first.Directory, "Acme.dll"), "first");

        Directory.EnumerateFileSystemEntries(second.Directory).Should().BeEmpty();
    }

    [Fact]
    public void A_staging_directory_is_gone_with_its_files_when_the_install_ends()
    {
        var staging = new PluginLayerStaging();
        Directory.CreateDirectory(Path.Combine(staging.Directory, "net11.0"));
        File.WriteAllText(Path.Combine(staging.Directory, "net11.0", "Acme.dll"), "bytes");

        staging.Dispose();

        Directory.Exists(staging.Directory).Should().BeFalse();
    }
}
