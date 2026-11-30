using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class EgressLogOptionsTests
{
    [Fact]
    public void Defaults_match_the_egress_logging_contract()
    {
        var options = new EgressLogOptions();

        options.RetentionDays.Should().Be(90);
        options.ChannelCapacity.Should().Be(10000);
        options.FlushWindow.Should().Be(TimeSpan.FromSeconds(2));
        options.FlushBatchSize.Should().Be(100);
        options.PerHostPerWindowCap.Should().Be(50);
    }

    [Fact]
    public void Binds_from_the_EgressLog_configuration_section()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EgressLog:RetentionDays"] = "30",
                ["EgressLog:ChannelCapacity"] = "500",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOptions<EgressLogOptions>().Bind(config.GetSection(EgressLogOptions.SectionName));
        using var sp = services.BuildServiceProvider();

        var resolved = sp.GetRequiredService<IOptions<EgressLogOptions>>().Value;
        resolved.RetentionDays.Should().Be(30);
        resolved.ChannelCapacity.Should().Be(500);
    }

    private static IServiceProvider BuildValidatedProvider(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services
            .AddOptions<EgressLogOptions>()
            .Bind(config.GetSection(EgressLogOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                o => o.FlushWindow > TimeSpan.Zero && o.FlushWindow <= TimeSpan.FromMinutes(5),
                "EgressLog:FlushWindow must be greater than zero and at most 5 minutes.")
            .ValidateOnStart();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("EgressLog:ChannelCapacity", "0")]
    [InlineData("EgressLog:FlushBatchSize", "0")]
    [InlineData("EgressLog:PerHostPerWindowCap", "0")]
    [InlineData("EgressLog:RetentionDays", "0")]
    public async Task Out_of_range_value_fails_validation_on_start(string key, string value)
    {
        var sp = BuildValidatedProvider(new Dictionary<string, string?> { [key] = value });

        var act = () => StartupOptionsValidation.ValidateAsync(sp);

        await act.Should().ThrowAsync<OptionsValidationException>();
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    [InlineData("00:06:00")]
    public async Task Out_of_range_FlushWindow_fails_validation_on_start(string flushWindow)
    {
        var sp = BuildValidatedProvider(new Dictionary<string, string?>
        {
            ["EgressLog:FlushWindow"] = flushWindow,
        });

        var act = () => StartupOptionsValidation.ValidateAsync(sp);

        await act.Should().ThrowAsync<OptionsValidationException>();
    }

    [Fact]
    public async Task In_range_values_pass_validation_on_start()
    {
        var sp = BuildValidatedProvider(new Dictionary<string, string?>
        {
            ["EgressLog:ChannelCapacity"] = "500",
            ["EgressLog:FlushBatchSize"] = "50",
            ["EgressLog:PerHostPerWindowCap"] = "10",
            ["EgressLog:RetentionDays"] = "30",
        });

        var act = () => StartupOptionsValidation.ValidateAsync(sp);

        await act.Should().NotThrowAsync();
    }
}
