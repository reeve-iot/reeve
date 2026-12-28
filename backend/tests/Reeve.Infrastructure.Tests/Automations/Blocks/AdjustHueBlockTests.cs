using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using static Reeve.Infrastructure.Tests.Automations.Blocks.PropertyBlockTestSupport;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class AdjustHueBlockTests
{
    private const string Color = "light.color";

    private readonly Guid deviceId = Guid.NewGuid();
    private readonly IDeviceService deviceService = Substitute.For<IDeviceService>();
    private readonly List<ColorValue> sent = [];
    private readonly ReeveDbContext db = CreateDb();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public AdjustHueBlockTests()
    {
        clock.UtcNow.Returns(Now);
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var value = call.ArgAt<CanonicalDeviceCommandRequest>(2).Values.Single().ColorValue!;
                sent.Add(value);
                Log(value, TimeSpan.Zero);
                return new DeviceCommandResponse(Guid.NewGuid(), deviceId, Color, CommandExecutionStatus.Accepted.ToString(), null, Now, Now);
            });
    }

    private void Light(ColorValue? reported, params string[] colorModes) =>
        SeedDevice(db, deviceId,
            new CanonicalContracts.LightDevice(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true, Color: reported),
            Described(DeviceType.Light,
                Present("light.isOn", CapabilityKind.Toggle),
                Present(Color, CapabilityKind.Color),
                Present("light.colorMode", CapabilityKind.OpenEnum) with { AllowedTokens = colorModes }));

    private void LightInMode(string mode, ColorValue reported) =>
        SeedDevice(db, deviceId,
            new CanonicalContracts.LightDevice(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true, Color: reported, ColorMode: mode),
            Described(DeviceType.Light,
                Present(Color, CapabilityKind.Color),
                Present("light.colorMode", CapabilityKind.OpenEnum) with { AllowedTokens = ["hs", "color_temp", "white"] }));

    private void Log(ColorValue color, TimeSpan ago) => Log(DeviceCommandValue.Color(Color, color), ago);

    private void Log(DeviceCommandValue command, TimeSpan ago)
    {
        var at = Now - ago;
        var entry = new DeviceCommandLog(Guid.NewGuid(), deviceId, null, command.Key,
            JsonSerializer.Serialize(new[] { command }, JsonSerializerOptions.Web),
            CommandExecutionStatus.Pending, at);
        entry.Complete(CommandExecutionStatus.Accepted, at, null);
        db.DeviceCommandLogs.Add(entry);
        db.SaveChanges();
    }

    private static ColorValue Hs(double hue, double saturation) =>
        new(1, 2, 3, ColorModel.HueSaturation, Hue: hue, Saturation: saturation);

    private async Task<object?> Turn(double delta, double? saturation = null)
    {
        var inputs = new Dictionary<string, object?>
        {
            ["Light"] = new DeviceRef(deviceId),
            ["Delta"] = delta,
            ["Saturation"] = saturation,
        };
        var outputs = await new AdjustHueBlock().ExecuteAsync(inputs, Context(db, deviceService, clock: clock), CancellationToken.None);
        return outputs["Hue"];
    }

    [Theory]
    [InlineData(350, 30, 20)]
    [InlineData(10, -30, 340)]
    [InlineData(100, 750, 130)]
    public async Task The_hue_wraps_around_the_wheel(double reported, double delta, double expected)
    {
        Light(Hs(reported, 60), "hs");

        (await Turn(delta)).Should().Be(expected);
        sent.Single().Hue.Should().Be(expected);
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(84.01574803149606, 360)]
    [InlineData(360, -720)]
    public async Task A_turn_that_changes_neither_hue_nor_saturation_sends_nothing(double reported, double delta)
    {
        Light(Hs(reported, 60), "hs");

        await Turn(delta);

        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_saturation_is_sent_without_a_turn()
    {
        Light(Hs(100, 60), "hs");

        await Turn(0, saturation: 30);

        sent.Should().ContainSingle().Which.Saturation.Should().Be(30);
    }

    [Theory]
    [InlineData("color_temp")]
    [InlineData("white")]
    public async Task A_white_lamp_still_reporting_a_tint_turns_from_hue_zero_at_full_saturation(string mode)
    {
        LightInMode(mode, Hs(30, 50));

        (await Turn(0)).Should().Be(0d);

        sent.Should().ContainSingle().Which.Should().Be(
            new ColorValue(255, 0, 0, ColorModel.HueSaturation, Hue: 0, Saturation: 100));
    }

    [Fact]
    public async Task A_white_lamp_is_turned_with_the_declared_colour_model_not_the_one_of_its_tint()
    {
        LightInMode("color_temp", Hs(30, 50) with { Model = ColorModel.Xy });

        await Turn(0);

        sent.Should().ContainSingle().Which.Model.Should().Be(ColorModel.HueSaturation);
    }

    [Fact]
    public async Task A_lamp_in_colour_mode_turns_from_its_reported_colour()
    {
        LightInMode("hs", Hs(30, 50));

        (await Turn(10)).Should().Be(40d);
        sent.Single().Saturation.Should().Be(50);
    }

    [Fact]
    public async Task A_colour_just_commanded_to_a_white_lamp_is_the_base()
    {
        LightInMode("color_temp", Hs(30, 50));
        Log(Hs(200, 80), TimeSpan.FromSeconds(1));

        (await Turn(10)).Should().Be(210d);
    }

    [Fact]
    public async Task A_white_commanded_after_the_colour_replaces_it_as_the_base()
    {
        Light(Hs(30, 50), "hs", "color_temp");
        Log(Hs(200, 80), TimeSpan.FromSeconds(1.5));
        Log(DeviceCommandValue.Number("light.colorTemperature", 3000), TimeSpan.FromSeconds(0.5));

        (await Turn(0)).Should().Be(0d);
        sent.Should().ContainSingle().Which.Saturation.Should().Be(100);
    }

    [Fact]
    public async Task A_newer_command_for_another_key_leaves_the_commanded_colour_as_the_base()
    {
        Light(Hs(30, 50), "hs");
        Log(Hs(200, 80), TimeSpan.FromSeconds(1.5));
        Log(DeviceCommandValue.Number("light.brightness", 40), TimeSpan.FromSeconds(0.5));

        (await Turn(10)).Should().Be(210d);
    }

    [Fact]
    public async Task A_full_turn_from_a_commanded_colour_sends_it_again()
    {
        Light(Hs(30, 50), "hs");
        Log(Hs(200, 80), TimeSpan.FromSeconds(1));

        await Turn(360);

        sent.Should().ContainSingle().Which.Hue.Should().Be(200);
    }

    [Fact]
    public async Task The_command_carries_rgb_that_matches_the_new_hue_and_the_lamps_saturation()
    {
        Light(Hs(0, 50), "hs");

        await Turn(120);

        sent.Should().ContainSingle().Which.Should().Be(
            new ColorValue(128, 255, 128, ColorModel.HueSaturation, Hue: 120, Saturation: 50));
    }

    [Fact]
    public async Task A_colour_just_commanded_wins_over_the_report_still_on_its_way()
    {
        Light(Hs(0, 100), "hs");
        Log(Hs(200, 100), TimeSpan.FromSeconds(1));

        (await Turn(10)).Should().Be(210d);
    }

    [Fact]
    public async Task A_colour_commanded_two_seconds_ago_gives_way_to_the_report()
    {
        Light(Hs(0, 100), "hs");
        Log(Hs(200, 100), TimeSpan.FromSeconds(2));

        (await Turn(10)).Should().Be(10d);
    }

    [Fact]
    public async Task Hue_and_saturation_are_derived_from_rgb_when_none_are_reported()
    {
        Light(new ColorValue(0, 0, 255, ColorModel.Xy, X: 0.15, Y: 0.06), "hs", "xy");

        (await Turn(60)).Should().Be(300d);

        sent.Should().ContainSingle().Which.Should().Be(
            new ColorValue(255, 0, 255, ColorModel.Xy, Hue: 300, Saturation: 100));
    }

    [Theory]
    [InlineData(255, 255, 255)]
    [InlineData(80, 80, 80)]
    public async Task A_white_or_grey_lamp_turns_at_full_saturation(byte red, byte green, byte blue)
    {
        Light(new ColorValue(red, green, blue), "hs");

        await Turn(120);

        sent.Single().Should().Be(new ColorValue(0, 255, 0, ColorModel.Rgb, Hue: 120, Saturation: 100));
    }

    [Fact]
    public async Task A_given_saturation_is_used_even_when_it_is_zero()
    {
        Light(Hs(0, 80), "hs");

        await Turn(120, saturation: 0);

        sent.Single().Saturation.Should().Be(0);
        sent.Single().Red.Should().Be(255);
    }

    [Theory]
    [InlineData(new[] { "hs", "xy", "color_temp" }, ColorModel.HueSaturation)]
    [InlineData(new[] { "xy", "color_temp" }, ColorModel.Xy)]
    [InlineData(new[] { "color_temp" }, ColorModel.Rgb)]
    public async Task A_lamp_reporting_no_colour_starts_at_hue_zero_in_a_model_it_declares(string[] modes, ColorModel model)
    {
        Light(null, modes);

        (await Turn(240)).Should().Be(240d);

        sent.Single().Should().Be(new ColorValue(0, 0, 255, model, Hue: 240, Saturation: 100));
    }

    [Theory]
    [InlineData(-1d)]
    [InlineData(101d)]
    public async Task A_saturation_outside_its_range_is_refused(double saturation)
    {
        Light(Hs(0, 100), "hs");

        var turn = () => Turn(10, saturation);

        await turn.Should().ThrowAsync<ArgumentException>().WithMessage("*between 0 and 100*");
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_light_without_a_colour_fails_as_a_missing_capability()
    {
        SeedDevice(db, deviceId,
            new CanonicalContracts.LightDevice(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true),
            Described(DeviceType.Light, Present("light.isOn", CapabilityKind.Toggle)));

        var turn = () => Turn(10);

        (await turn.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(DeviceModelFindingCodes.CapabilityMissing);
        sent.Should().BeEmpty();
    }
}
