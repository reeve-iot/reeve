using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLayerStagingTests
{
    [Fact]
    public void Two_stagings_of_one_plugin_do_not_share_a_directory()
    {
        using var first = PluginLayerStaging.Create(Path.GetTempPath());
        using var second = PluginLayerStaging.Create(Path.GetTempPath());

        File.WriteAllText(Path.Combine(first.Directory, "Acme.dll"), "first");

        Directory.EnumerateFileSystemEntries(second.Directory).Should().BeEmpty();
    }

    [Fact]
    public void A_staging_directory_is_gone_with_its_files_when_the_install_ends()
    {
        var staging = PluginLayerStaging.Create(Path.GetTempPath());
        Directory.CreateDirectory(Path.Combine(staging.Directory, "net11.0"));
        File.WriteAllText(Path.Combine(staging.Directory, "net11.0", "Acme.dll"), "bytes");

        staging.Dispose();

        Directory.Exists(staging.Directory).Should().BeFalse();
    }

    [Fact]
    public void A_temporary_directory_that_cannot_hold_a_directory_is_refused_by_name()
    {
        var root = Path.GetTempFileName();
        try
        {
            var create = () => PluginLayerStaging.Create(root);

            var refusal = create.Should().Throw<PluginInstallFailedException>().Which;
            refusal.Reason.Should().Be(PluginInstallFailedException.PluginDirectoryNotWritableReason);
            refusal.Message.Should().Contain($"'{root}'");
            refusal.InnerException.Should().BeAssignableTo<IOException>();
        }
        finally
        {
            File.Delete(root);
        }
    }
}
