using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ResolvePluginsRootTests
{
    [Fact]
    public void Prefers_custom_directory_when_set()
    {
        var root = PluginRepositoryService.ResolveInstallRoot(new PluginsOptions
        {
            PluginsDirectory = "plugins",
            CustomPluginsDirectory = "/var/lib/reeve/plugins",
        });

        root.Should().Be("/var/lib/reeve/plugins",
            "installs must be written to the persistent custom root when one is configured");
    }

    [Fact]
    public void Falls_back_to_relative_bundled_directory_resolved_under_base_dir_when_custom_is_null()
    {
        var root = PluginRepositoryService.ResolveInstallRoot(new PluginsOptions
        {
            PluginsDirectory = "plugins",
            CustomPluginsDirectory = null,
        });

        root.Should().Be(Path.Combine(AppContext.BaseDirectory, "plugins"));
    }

    [Fact]
    public void Falls_back_to_default_plugins_when_bundled_directory_is_blank_and_custom_is_null()
    {
        var root = PluginRepositoryService.ResolveInstallRoot(new PluginsOptions
        {
            PluginsDirectory = "   ",
            CustomPluginsDirectory = null,
        });

        root.Should().Be(Path.Combine(AppContext.BaseDirectory, "plugins"));
    }
}
