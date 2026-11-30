using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginVerifiedKeysOptionsTests
{
    [Fact]
    public void VerifiedPublicKeys_binds_from_configuration_section()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Plugins:VerifiedPublicKeys:0"] = "key-one",
                ["Plugins:VerifiedPublicKeys:1"] = "key-two",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddOptions<PluginsOptions>().Bind(config.GetSection(PluginsOptions.SectionName));
        var sp = services.BuildServiceProvider();
        var resolved = sp.GetRequiredService<IOptions<PluginsOptions>>().Value;

        resolved.VerifiedPublicKeys.Should().BeEquivalentTo(new[] { "key-one", "key-two" });
    }

    [Fact]
    public void Bound_options_expose_IOptionsMonitor_for_runtime_rotation()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Plugins:VerifiedPublicKeys:0"] = "trusted-key",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddOptions<PluginsOptions>().Bind(config.GetSection(PluginsOptions.SectionName));
        var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<PluginsOptions>>();
        monitor.CurrentValue.VerifiedPublicKeys.Should().Contain("trusted-key",
            because: "verified flag must be re-evaluated on each catalog query via IOptionsMonitor.CurrentValue");
    }
}
