using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginsOptionsValidatorTests
{
    [Fact]
    public void The_defaults_are_accepted()
    {
        new PluginsOptionsValidator().Validate(null, new PluginsOptions()).Failed.Should().BeFalse();
    }

    [Fact]
    public void A_plugin_cache_that_holds_nothing_is_refused()
    {
        new PluginsOptionsValidator().Validate(null, new PluginsOptions { CacheMaxEntries = 0 }).Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("16", true)]
    public async Task The_host_boots_only_with_a_plugin_cache_that_holds_something(string entries, bool boots)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Plugins:CacheMaxEntries"] = entries })
            .Build();
        await using var provider = new ServiceCollection().AddPluginsOptions(config).BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        if (boots)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            await act.Should().ThrowAsync<OptionsValidationException>();
        }
    }
}
