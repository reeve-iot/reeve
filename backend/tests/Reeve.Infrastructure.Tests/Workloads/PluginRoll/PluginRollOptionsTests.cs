using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollOptionsTests
{
    private static ValidateOptionsResult Validate(PluginRollOptions options, int shutdownSeconds = 30)
        => new PluginRollOptionsValidator(Options.Create(new HostingOptions { ShutdownTimeoutSeconds = shutdownSeconds }))
            .Validate(null, options);

    private static ServiceProvider Provider(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddPluginRollOptions();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_defaults_are_valid()
    {
        Validate(new PluginRollOptions()).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void The_target_is_the_configured_fleet_size_on_a_clustered_host()
    {
        PluginRollFleet.SizeOf(new PluginRollOptions { FleetSize = 3 }, clustered: true).Should().Be(3);
    }

    [Fact]
    public void An_unclustered_host_is_a_fleet_of_one_even_when_a_larger_target_is_configured()
    {
        PluginRollFleet.SizeOf(new PluginRollOptions { FleetSize = 3 }, clustered: false).Should().Be(1);
    }

    [Fact]
    public void A_roll_in_flight_on_a_clustered_host_without_a_fleet_size_falls_back_to_one()
    {
        PluginRollFleet.SizeOf(new PluginRollOptions(), clustered: true).Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_fleet_size_below_one_is_refused(int size)
    {
        var result = Validate(new PluginRollOptions { FleetSize = size });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("FleetSize");
        Validate(new PluginRollOptions { FleetSize = 1 }).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(20, 30)]
    public void A_turn_budget_not_above_the_lease_is_refused(int budget, int lease)
    {
        var result = Validate(new PluginRollOptions { TurnBudgetSeconds = budget, TurnLeaseSeconds = lease });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("TurnBudgetSeconds").And.Contain("TurnLeaseSeconds");
        Validate(new PluginRollOptions { TurnBudgetSeconds = lease + 1, TurnLeaseSeconds = lease }).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(30, 16)]
    [InlineData(25, 13)]
    public void A_drain_above_half_the_shutdown_budget_is_refused(int shutdown, int drain)
    {
        var result = Validate(new PluginRollOptions { TurnDrainSeconds = drain }, shutdown);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("TurnDrainSeconds").And.Contain("ShutdownTimeoutSeconds");
    }

    [Theory]
    [InlineData(30, 15)]
    [InlineData(25, 12)]
    public void A_drain_of_at_most_half_the_shutdown_budget_is_accepted(int shutdown, int drain)
    {
        Validate(new PluginRollOptions { TurnDrainSeconds = drain }, shutdown).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(nameof(PluginRollOptions.TurnBudgetSeconds))]
    [InlineData(nameof(PluginRollOptions.NudgeRetrySeconds))]
    [InlineData(nameof(PluginRollOptions.TurnLeaseSeconds))]
    [InlineData(nameof(PluginRollOptions.ReplicaLivenessSeconds))]
    [InlineData(nameof(PluginRollOptions.TurnDrainSeconds))]
    public void Non_positive_seconds_are_refused(string key)
    {
        foreach (var value in new[] { "0", "-5" })
        {
            var options = Provider(new() { [$"{PluginRollOptions.SectionName}:{key}"] = value })
                .GetRequiredService<IOptions<PluginRollOptions>>();

            var act = () => options.Value;

            act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(key);
        }
    }

    [Fact]
    public void The_section_binds_from_configuration()
    {
        var options = Provider(new()
        {
            ["Workloads:PluginRoll:TurnBudgetSeconds"] = "600",
            ["Workloads:PluginRoll:NudgeRetrySeconds"] = "20",
            ["Workloads:PluginRoll:TurnLeaseSeconds"] = "45",
            ["Workloads:PluginRoll:ReplicaLivenessSeconds"] = "40",
            ["Workloads:PluginRoll:TurnDrainSeconds"] = "12",
            ["Workloads:PluginRoll:FleetSize"] = "3",
        }).GetRequiredService<IOptions<PluginRollOptions>>().Value;

        options.TurnBudget.Should().Be(TimeSpan.FromSeconds(600));
        options.NudgeRetry.Should().Be(TimeSpan.FromSeconds(20));
        options.TurnLease.Should().Be(TimeSpan.FromSeconds(45));
        options.ReplicaLiveness.Should().Be(TimeSpan.FromSeconds(40));
        options.TurnDrain.Should().Be(TimeSpan.FromSeconds(12));
        options.FleetSize.Should().Be(3);
    }

    [Fact]
    public async Task The_section_validates_on_start()
    {
        using var provider = Provider(new() { ["Workloads:PluginRoll:FleetSize"] = "0" });

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        (await act.Should().ThrowAsync<OptionsValidationException>()).Which.Message.Should().Contain("FleetSize");
    }

    [Fact]
    public async Task A_valid_section_passes_the_start_check()
    {
        using var provider = Provider(new() { ["Workloads:PluginRoll:FleetSize"] = "2" });

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        await act.Should().NotThrowAsync();
    }
}
