using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class LogicalDeviceTilePreferencesMappingTests
{
    [Fact]
    public void Typed_device_preferences_mapping_preserves_values_and_auto_state_line()
    {
        var preferences = new BasicTilePreferences("brightness", null, BasicTileVisibility.Hidden);

        var dto = Reeve.Infrastructure.Devices.DeviceService.MapBasicTilePreferences(preferences);

        dto.Should().BeEquivalentTo(new Reeve.Contracts.Devices.BasicTilePreferencesDto(
            "brightness", Reeve.Contracts.Devices.BasicTileStateLineDto.Auto,
            Reeve.Contracts.Devices.BasicTileVisibility.Hidden));
    }

    [Fact]
    public void Typed_device_preferences_mapping_carries_what_the_device_is_shown_as()
    {
        var shownAsLight = new BasicTilePreferences(presentsAs: BasicTilePresentation.Light);

        Reeve.Infrastructure.Devices.DeviceService.MapBasicTilePreferences(shownAsLight)!.PresentsAs
            .Should().Be(Reeve.Contracts.Devices.BasicTilePresentation.Light);
        Reeve.Infrastructure.Devices.DeviceService.MapBasicTilePreferences(new BasicTilePreferences("brightness"))!.PresentsAs
            .Should().Be(Reeve.Contracts.Devices.BasicTilePresentation.Auto);
    }

    [Fact]
    public void An_outlet_choice_reaches_the_client_as_an_outlet()
    {
        var shownAsOutlet = new BasicTilePreferences(presentsAs: BasicTilePresentation.Outlet);

        Reeve.Infrastructure.Devices.DeviceService.MapBasicTilePreferences(shownAsOutlet)!.PresentsAs
            .Should().Be(Reeve.Contracts.Devices.BasicTilePresentation.Outlet);
    }

    [Theory]
    [InlineData("Switch", BasicTilePresentation.Light, false)]
    [InlineData("Switch", BasicTilePresentation.Outlet, false)]
    [InlineData("Outlet", BasicTilePresentation.Light, false)]
    [InlineData("Outlet", BasicTilePresentation.Outlet, true)]
    [InlineData("Light", BasicTilePresentation.Light, true)]
    [InlineData("Fan", BasicTilePresentation.Outlet, true)]
    [InlineData("Fan", BasicTilePresentation.Light, true)]
    [InlineData("switch", BasicTilePresentation.Outlet, false)]
    [InlineData("Fan", BasicTilePresentation.Auto, false)]
    [InlineData("Outlet", BasicTilePresentation.Auto, false)]
    public void Only_a_switch_can_be_shown_as_an_outlet_and_only_a_switch_or_outlet_as_a_light(
        string deviceType, BasicTilePresentation presentsAs, bool refused)
    {
        (LogicalDeviceService.PresentsAsRefusal(deviceType, presentsAs) is not null).Should().Be(refused);
    }

    [Fact]
    public void Presents_as_goes_over_the_wire_by_name_and_an_older_client_that_omits_it_reads_as_auto()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var shownAsLight = new Reeve.Contracts.Devices.BasicTilePreferencesDto(
            "auto", Reeve.Contracts.Devices.BasicTileStateLineDto.Auto, Reeve.Contracts.Devices.BasicTileVisibility.Auto)
        { PresentsAs = Reeve.Contracts.Devices.BasicTilePresentation.Light };

        System.Text.Json.JsonSerializer.Serialize(shownAsLight, web).Should().Contain("\"presentsAs\":\"light\"");

        var older = System.Text.Json.JsonSerializer.Deserialize<Reeve.Contracts.Devices.BasicTilePreferencesDto>(
            """{"quickAction":"auto","stateLine":"auto","visibility":"shown"}""", web)!;
        older.PresentsAs.Should().Be(Reeve.Contracts.Devices.BasicTilePresentation.Auto);
    }

    [Fact]
    public void A_presents_as_name_this_build_does_not_know_reads_as_auto_and_never_fails_the_list_it_is_in()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        const string list = """
            [ {"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":"light"},
              {"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":"hologram"},
              {"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":{"future":[1,2]}},
              {"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":"outlet"} ]
            """;

        var read = System.Text.Json.JsonSerializer.Deserialize<Reeve.Contracts.Devices.BasicTilePreferencesDto[]>(list, web)!;

        read.Select(p => p.PresentsAs).Should().Equal(
            Reeve.Contracts.Devices.BasicTilePresentation.Light,
            Reeve.Contracts.Devices.BasicTilePresentation.Auto,
            Reeve.Contracts.Devices.BasicTilePresentation.Auto,
            Reeve.Contracts.Devices.BasicTilePresentation.Outlet);
    }

    [Theory]
    [InlineData(Reeve.Contracts.Devices.BasicTilePresentation.Auto, "auto")]
    [InlineData(Reeve.Contracts.Devices.BasicTilePresentation.Light, "light")]
    [InlineData(Reeve.Contracts.Devices.BasicTilePresentation.Outlet, "outlet")]
    public void Presents_as_survives_a_round_trip_by_name(Reeve.Contracts.Devices.BasicTilePresentation presentsAs, string name)
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var dto = new Reeve.Contracts.Devices.BasicTilePreferencesDto(
            "auto", Reeve.Contracts.Devices.BasicTileStateLineDto.Auto, Reeve.Contracts.Devices.BasicTileVisibility.Auto)
        { PresentsAs = presentsAs };

        var json = System.Text.Json.JsonSerializer.Serialize(dto, web);

        json.Should().Contain($"\"presentsAs\":\"{name}\"");
        System.Text.Json.JsonSerializer.Deserialize<Reeve.Contracts.Devices.BasicTilePreferencesDto>(json, web)!.PresentsAs.Should().Be(presentsAs);
    }

    [Fact]
    public void ToDto_preserves_basic_tile_preferences()
    {
        var now = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
        var source = new DeviceSource(Guid.NewGuid(), "ext", "Light", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, now);
        device.SetBasicTilePreferences(new BasicTilePreferences("brightness", ["temperature", "humidity"], BasicTileVisibility.Shown), now.AddSeconds(1));

        var dto = device.ToDto(now, new AutomationFreshnessOptions(), UnwrittenDeviceStates.None);

        dto.BasicTilePreferences.Should().BeEquivalentTo(new Reeve.Contracts.Devices.BasicTilePreferencesDto(
            "brightness", Reeve.Contracts.Devices.BasicTileStateLineDto.FromKeys(["temperature", "humidity"]),
            Reeve.Contracts.Devices.BasicTileVisibility.Shown));
    }
}
