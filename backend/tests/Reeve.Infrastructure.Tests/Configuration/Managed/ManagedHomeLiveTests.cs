using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedHomeLiveTests : IDisposable
{
    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Document(string timeZone, string name = "Cabin") =>
        "{ \"Managed\": { \"Home\": { \"Name\": \"" + name + "\", \"TimeZoneId\": \"" + timeZone + "\", \"Latitude\": 52.2, \"Longitude\": 21.0 } } }";

    [Fact]
    public async Task The_declared_home_reaches_the_reader_that_cannot_skip_at_boot()
    {
        harness.Write("home.json", Document("Europe/Warsaw"));
        harness.BootHome();

        await harness.ValidateAsync();

        harness.HomeProvider.Current.Should().Be(new HomeConfig("Cabin", 52.2, 21.0, 100, "Europe/Warsaw", null, null));
        harness.HomeProvider.Installed.IsCompletedSuccessfully.Should().BeTrue();
        harness.Provider!.GetRequiredService<IFeatureConfig<HomeConfig>>().IsManaged.Should().BeTrue();
    }

    [Fact]
    public async Task A_changed_time_zone_replaces_the_home_without_a_restart()
    {
        harness.Write("home.json", Document("Europe/Warsaw"));
        harness.BootHome();
        await harness.ValidateAsync();

        harness.Write("home.json", Document("America/New_York"));
        harness.Poll();

        harness.HomeProvider.Current!.TimeZoneId.Should().Be("America/New_York");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task An_invalid_time_zone_after_boot_keeps_the_last_valid_home_and_reports()
    {
        harness.Write("home.json", Document("Europe/Warsaw"));
        harness.BootHome();
        await harness.ValidateAsync();

        harness.Write("home.json", Document("Mars/Olympus"));
        harness.Poll();

        harness.HomeProvider.Current!.TimeZoneId.Should().Be("Europe/Warsaw");
        harness.Error!.Feature.Should().Be(FeatureKeys.Home);
    }

    [Fact]
    public async Task A_misspelled_key_stops_the_boot_and_names_the_key()
    {
        harness.Write("home.json", """{ "Managed": { "Home": { "Name": "Cabin", "TimeZone": "Europe/Warsaw" } } }""");
        harness.BootHome();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Reasons.Should().Contain(reason => reason.Contains("TimeZone "));
    }

    [Fact]
    public async Task A_home_section_without_a_time_zone_stops_the_boot()
    {
        harness.Write("home.json", """{ "Managed": { "Home": { "Name": "Cabin" } } }""");
        harness.BootHome();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Reasons.Should().ContainSingle().Which.Should().StartWith("TimeZoneId");
    }
}
