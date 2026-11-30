using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class WebAuthnResidentKeyOptionTests
{
    private const string ChartEnvName = "Authentication__WebAuthn__ResidentKeyRequirement";

    [Fact]
    public void An_operator_who_configures_nothing_gets_preferred()
    {
        new WebAuthnOptions().ResidentKeyRequirement
            .Should().Be(WebAuthnResidentKeyRequirement.Preferred);
    }

    [Theory]
    [InlineData("preferred", WebAuthnResidentKeyRequirement.Preferred)]
    [InlineData("discouraged", WebAuthnResidentKeyRequirement.Discouraged)]
    [InlineData("required", WebAuthnResidentKeyRequirement.Required)]
    public void The_lowercase_spellings_a_deployment_writes_bind_to_the_option(
        string configured,
        WebAuthnResidentKeyRequirement expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ChartEnvName.Replace("__", ":", StringComparison.Ordinal)] = configured,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOptions<WebAuthnOptions>().Bind(configuration.GetSection(WebAuthnOptions.SectionName));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<WebAuthnOptions>>().Value
            .ResidentKeyRequirement.Should().Be(expected);
    }

    [Fact]
    public void An_absent_section_leaves_the_default_in_place()
    {
        var services = new ServiceCollection();
        services.AddOptions<WebAuthnOptions>().Bind(
            new ConfigurationBuilder().AddInMemoryCollection([]).Build().GetSection(WebAuthnOptions.SectionName));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<WebAuthnOptions>>().Value
            .ResidentKeyRequirement.Should().Be(WebAuthnResidentKeyRequirement.Preferred);
    }
}
