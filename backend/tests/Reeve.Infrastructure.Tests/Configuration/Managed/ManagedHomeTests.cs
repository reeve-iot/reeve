using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedHomeTests
{
    private static ManagedHomeOptions Valid() => new()
    {
        Name = "Cabin",
        Latitude = 52.2297,
        Longitude = 21.0122,
        RadiusMeters = 150,
        TimeZoneId = "Europe/Warsaw",
        Locale = "pl-PL",
        Currency = "PLN",
    };

    [Fact]
    public void A_complete_section_is_valid_and_builds_the_record_it_declares()
    {
        var options = Valid();

        ManagedHome.Validate(options).Should().BeEmpty();

        ManagedHome.Build(options).Should().Be(new HomeConfig("Cabin", 52.2297, 21.0122, 150, "Europe/Warsaw", "pl-PL", "PLN"));
    }

    [Fact]
    public void Only_the_name_and_the_time_zone_are_required_and_the_rest_takes_what_an_unset_home_has()
    {
        var options = new ManagedHomeOptions { Name = " Cabin ", TimeZoneId = "Etc/UTC" };

        ManagedHome.Validate(options).Should().BeEmpty();

        ManagedHome.Build(options).Should().Be(new HomeConfig("Cabin", null, null, 100, "Etc/UTC", null, null));
    }

    [Fact]
    public void A_missing_name_and_a_missing_time_zone_are_both_reported()
    {
        var problems = ManagedHome.Validate(new ManagedHomeOptions());

        problems.Should().Contain(p => p.StartsWith("Name")).And.Contain(p => p.StartsWith("TimeZoneId"));
    }

    [Theory]
    [InlineData("Mars/Olympus")]
    [InlineData("   ")]
    public void A_time_zone_this_host_cannot_resolve_is_refused(string timeZone)
    {
        var options = Valid();
        options.TimeZoneId = timeZone;

        ManagedHome.Validate(options).Should().ContainSingle().Which.Should().StartWith("TimeZoneId");
    }

    [Theory]
    [InlineData(91, 0, 100)]
    [InlineData(-91, 0, 100)]
    [InlineData(0, 181, 100)]
    [InlineData(0, -181, 100)]
    [InlineData(0, 0, 0)]
    [InlineData(0, 0, 100001)]
    [InlineData(double.NaN, 0, 100)]
    [InlineData(0, double.PositiveInfinity, 100)]
    public void A_coordinate_or_radius_outside_what_the_api_accepts_is_refused(double latitude, double longitude, double radius)
    {
        var options = Valid();
        options.Latitude = latitude;
        options.Longitude = longitude;
        options.RadiusMeters = radius;

        ManagedHome.Validate(options).Should().ContainSingle();
    }

    [Theory]
    [InlineData(52.2, null, "Longitude")]
    [InlineData(null, 21.0, "Latitude")]
    public void One_coordinate_without_the_other_is_refused_by_name(double? latitude, double? longitude, string missing)
    {
        var options = new ManagedHomeOptions { Name = "Cabin", TimeZoneId = "Etc/UTC", Latitude = latitude, Longitude = longitude };

        ManagedHome.Validate(options).Should().ContainSingle().Which.Should().StartWith(missing);
    }

    [Theory]
    [InlineData("not a locale", "PLN")]
    [InlineData("pl-PL", "pln")]
    [InlineData("pl-PL", "ZZZ9")]
    public void A_locale_or_currency_the_onboarding_would_refuse_is_refused(string locale, string currency)
    {
        var options = Valid();
        options.Locale = locale;
        options.Currency = currency;

        ManagedHome.Validate(options).Should().ContainSingle();
    }

    [Fact]
    public void A_name_longer_than_the_column_is_refused()
    {
        var options = Valid();
        options.Name = new string('n', ManagedHome.MaxNameLength + 1);

        ManagedHome.Validate(options).Should().ContainSingle().Which.Should().StartWith("Name");
    }

    [Fact]
    public void An_applied_declaration_is_installed_and_logged_under_the_feature_without_its_coordinates()
    {
        var recorder = new TrustedKeysLogRecorder();
        using var services = new ServiceCollection().AddLogging(b => b.AddProvider(recorder)).AddSingleton(HomeConfigs.Provider()).BuildServiceProvider();
        var declared = ManagedHome.Build(Valid());

        ManagedHome.Binding.Changed(services)(declared);

        services.GetRequiredService<HomeConfigProvider>().Current.Should().Be(declared);
        var entry = recorder.Entries.Should().ContainSingle().Subject;
        entry.Category.Should().EndWith(FeatureKeys.Home);
        entry.Level.Should().Be(LogLevel.Information);
        (entry.Values["Name"], entry.Values["TimeZoneId"], entry.Values["Locale"], entry.Values["Currency"], entry.Values["Location"])
            .Should().Be(("Cabin", "Europe/Warsaw", "pl-PL", "PLN", "a location"));
        entry.Values.Values.Should().NotContain(value => value is double && ((double)value == 52.2297 || (double)value == 21.0122));
    }
}
