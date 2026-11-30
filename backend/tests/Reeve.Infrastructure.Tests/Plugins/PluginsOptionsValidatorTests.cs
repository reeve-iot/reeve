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
    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(TimeSpan interval) =>
        new PluginsOptionsValidator().Validate(null, new PluginsOptions { InstanceSweepInterval = interval });

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(3601)]
    public void An_interval_outside_the_stated_range_is_refused(int seconds)
    {
        Validate(TimeSpan.FromSeconds(seconds)).Failed.Should().BeTrue();
    }

    [Fact]
    public void A_plugin_cache_that_holds_nothing_is_refused()
    {
        new PluginsOptionsValidator().Validate(null, new PluginsOptions { CacheMaxEntries = 0 }).Failed.Should().BeTrue();
    }

    [Fact]
    public void The_default_interval_is_accepted()
    {
        Validate(new PluginsOptions().InstanceSweepInterval).Failed.Should().BeFalse();
    }

    [Fact]
    public void The_shortest_allowed_interval_is_accepted()
    {
        Validate(TimeSpan.FromSeconds(1)).Failed.Should().BeFalse();
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    [InlineData("01:00:01")]
    public async Task An_interval_outside_the_stated_range_refuses_the_boot(string interval)
    {
        using var provider = ProviderFor(interval);

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        await act.Should().ThrowAsync<OptionsValidationException>();
    }

    [Fact]
    public async Task An_interval_inside_the_stated_range_boots()
    {
        using var provider = ProviderFor("00:00:30");

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        await act.Should().NotThrowAsync();
    }

    private static ServiceProvider ProviderFor(string interval)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Plugins:InstanceSweepInterval"] = interval,
            })
            .Build();

        return new ServiceCollection().AddPluginsOptions(config).BuildServiceProvider();
    }
}
