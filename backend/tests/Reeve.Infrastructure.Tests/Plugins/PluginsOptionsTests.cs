using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginsOptionsTests
{
    [Fact]
    public void PluginsDirectory_binds_from_the_Plugins_configuration_section()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Plugins:PluginsDirectory"] = "/srv/development-plugins",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOptions<PluginsOptions>().Bind(config.GetSection(PluginsOptions.SectionName));
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<IOptions<PluginsOptions>>().Value
            .PluginsDirectory.Should().Be("/srv/development-plugins");
    }
}
