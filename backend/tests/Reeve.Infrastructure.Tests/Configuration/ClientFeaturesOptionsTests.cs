using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class ClientFeaturesOptionsTests
{
    [Fact]
    public void MatterBridge_defaults_to_false_so_an_unconfigured_deployment_hides_the_menu()
    {
        new ClientFeaturesOptions().MatterBridge.Should().BeFalse();
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void MatterBridge_binds_from_the_Features_configuration_section(string configured, bool expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:MatterBridge"] = configured,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOptions<ClientFeaturesOptions>().Bind(config.GetSection(ClientFeaturesOptions.SectionName));
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<IOptions<ClientFeaturesOptions>>().Value
            .MatterBridge.Should().Be(expected);
    }

    [Fact]
    public void Absent_Features_section_leaves_MatterBridge_false()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection();
        services.AddOptions<ClientFeaturesOptions>().Bind(config.GetSection(ClientFeaturesOptions.SectionName));
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<IOptions<ClientFeaturesOptions>>().Value
            .MatterBridge.Should().BeFalse();
    }
}
