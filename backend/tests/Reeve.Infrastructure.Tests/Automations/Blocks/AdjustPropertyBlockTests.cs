using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using static Reeve.Infrastructure.Tests.Automations.Blocks.PropertyBlockTestSupport;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class AdjustPropertyBlockTests
{
    private const string Brightness = "light.brightness";

    private readonly Guid deviceId = Guid.NewGuid();
    private readonly IDeviceService deviceService = Substitute.For<IDeviceService>();
    private readonly MovableClock clock = new();
    private readonly List<double> sent = [];
    private readonly ReeveDbContext db = CreateDb();

    public AdjustPropertyBlockTests()
    {
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var value = call.ArgAt<CanonicalDeviceCommandRequest>(2).Values.Single().NumberValue!.Value;
                sent.Add(value);
                Log(value, CommandExecutionStatus.Accepted, TimeSpan.Zero);
                return new DeviceCommandResponse(Guid.NewGuid(), deviceId, Brightness, CommandExecutionStatus.Accepted.ToString(), null, clock.UtcNow, clock.UtcNow);
            });
    }

    private void Light(int? stored = 40, double? min = null, double? max = null) =>
        SeedDevice(db, deviceId,
            new CanonicalContracts.LightDevice(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true, Brightness: stored),
            Described(DeviceType.Light,
                Present("light.isOn", CapabilityKind.Toggle),
                Present(Brightness, CapabilityKind.Number) with { Min = min, Max = max }));

    private const string Temperature = "light.colorTemperature";

    private void Lamp(int? temperature, string? mode, bool colour = false) =>
        SeedDevice(db, deviceId,
            new CanonicalContracts.LightDevice(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true,
                ColorTemperature: temperature, ColorMode: mode),
            Described(DeviceType.Light,
                Present(Temperature, CapabilityKind.Number) with { Min = 2000, Max = 6500 },
                Present("light.colorMode", CapabilityKind.OpenEnum) with { AllowedTokens = ["hs", "color_temp"] },
                Present(colour ? "light.color" : "light.isOn", colour ? CapabilityKind.Color : CapabilityKind.Toggle)));

    private void LogColour(TimeSpan ago)
    {
        var at = clock.UtcNow - ago;
        var command = DeviceCommandValue.Color("light.color", new ColorValue(255, 0, 0, ColorModel.HueSaturation, Hue: 0, Saturation: 100));
        var entry = new DeviceCommandLog(Guid.NewGuid(), deviceId, null, command.Key,
            JsonSerializer.Serialize(new[] { command }, JsonSerializerOptions.Web), CommandExecutionStatus.Pending, at);
        entry.Complete(CommandExecutionStatus.Accepted, at, null);
        db.DeviceCommandLogs.Add(entry);
        db.SaveChanges();
    }

    [Theory]
    [InlineData(4000, 2700.0, 100, 2800)]
    [InlineData(4000, null, 100, 4100)]
    [InlineData(null, 2700.0, 100, 2800)]
    [InlineData(6500, null, 100, 6500)]
    [InlineData(6500, null, 0, 6500)]
    public async Task A_lamp_showing_a_colour_is_always_sent_a_temperature_from_the_initial_or_stored_one(
        int? stored, double? initial, double delta, double expected)
    {
        Lamp(stored, "hs");

        (await Adjust(delta, key: Temperature, initial: initial)).Should().Be(expected);

        sent.Should().Equal(expected);
    }

    [Theory]
    [InlineData(6500, 2700.0, 6500)]
    [InlineData(null, 6500.0, 6500)]
    public async Task A_colour_lamp_that_reports_no_mode_is_sent_the_temperature_it_already_holds(
        int? stored, double? initial, double expected)
    {
        Lamp(stored, mode: null, colour: true);

        (await Adjust(100, key: Temperature, initial: initial)).Should().Be(expected);

        sent.Should().Equal(expected);
    }

    [Fact]
    public async Task A_lamp_without_colour_that_reports_no_mode_sends_nothing_at_the_limit()
    {
        Lamp(6500, mode: null);

        await Adjust(100, key: Temperature);

        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_colour_commanded_after_the_temperature_counts_before_the_lamp_reports_it()
    {
        Lamp(6500, "color_temp");
        Log(3000, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(1.5), Temperature);
        LogColour(TimeSpan.FromSeconds(0.5));

        (await Adjust(100, key: Temperature)).Should().Be(6500d);

        sent.Should().Equal(6500);
    }

    [Fact]
    public async Task A_temperature_commanded_after_the_colour_is_the_base_while_the_mode_still_says_colour()
    {
        Lamp(4000, "hs");
        LogColour(TimeSpan.FromSeconds(1.5));
        Log(3000, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(0.5), Temperature);

        (await Adjust(100, key: Temperature, initial: 2700)).Should().Be(3100d);
    }

    [Fact]
    public async Task A_lamp_showing_white_at_the_limit_sends_nothing()
    {
        Lamp(6500, "color_temp");

        await Adjust(100, key: Temperature, initial: 2700);

        sent.Should().BeEmpty();
    }

    private void Log(double value, CommandExecutionStatus status, TimeSpan ago, string key = Brightness)
    {
        var at = clock.UtcNow - ago;
        var entry = new DeviceCommandLog(Guid.NewGuid(), deviceId, null, key,
            JsonSerializer.Serialize(new[] { DeviceCommandValue.Number(key, value) }, JsonSerializerOptions.Web),
            CommandExecutionStatus.Pending, at);
        if (status != CommandExecutionStatus.Pending)
            entry.Complete(status, at, null);
        db.DeviceCommandLogs.Add(entry);
        db.SaveChanges();
    }

    private async Task<object?> Adjust(double delta, double? minimum = null, double? maximum = null, string key = Brightness, double? initial = null)
    {
        var inputs = new Dictionary<string, object?>(Target(deviceId, key))
        {
            ["Delta"] = delta,
            ["Minimum"] = minimum,
            ["Maximum"] = maximum,
            ["InitialValue"] = initial,
        };
        var outputs = await new AdjustPropertyBlock().ExecuteAsync(inputs, Context(db, deviceService, clock: clock), CancellationToken.None);
        return outputs["Value"];
    }

    [Fact]
    public async Task A_command_just_accepted_wins_over_the_state_the_device_has_not_reported_yet()
    {
        Light(stored: 40);
        Log(60, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(1));

        var value = await Adjust(5);

        value.Should().Be(65d);
        sent.Should().Equal(65);
    }

    [Fact]
    public async Task A_command_accepted_two_seconds_ago_is_ignored()
    {
        Light(stored: 40);
        Log(60, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(2));

        (await Adjust(5)).Should().Be(45d);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Failed)]
    [InlineData(CommandExecutionStatus.TimedOut)]
    [InlineData(CommandExecutionStatus.Pending)]
    public async Task A_command_that_was_not_accepted_is_ignored(CommandExecutionStatus status)
    {
        Light(stored: 40);
        Log(60, status, TimeSpan.FromSeconds(1));

        (await Adjust(5)).Should().Be(45d);
    }

    [Fact]
    public async Task The_latest_accepted_command_is_the_base()
    {
        Light(stored: 40);
        Log(80, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(1.5));
        Log(60, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(0.5));

        (await Adjust(5)).Should().Be(65d);
    }

    [Fact]
    public async Task Two_adjustments_in_a_row_accumulate_while_the_state_stays_behind()
    {
        Light(stored: 40);

        await Adjust(5);
        clock.UtcNow += TimeSpan.FromMilliseconds(500);
        await Adjust(5);

        sent.Should().Equal(45, 50);
    }

    [Fact]
    public async Task A_newer_command_for_another_key_leaves_the_commanded_value_as_the_base()
    {
        Light(stored: 40);
        Log(60, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(1.5));
        Log(3000, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(0.5), "light.colorTemperature");

        (await Adjust(5)).Should().Be(65d);
    }

    [Fact]
    public async Task Turning_on_at_a_limit_keeps_the_commanded_value_as_the_base()
    {
        Light(stored: 40, max: 100);
        Log(100, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(1));

        await Adjust(5);
        clock.UtcNow += TimeSpan.FromSeconds(1.5);

        (await Adjust(5)).Should().Be(100d);
        sent.Should().Equal(100, 100);
    }

    [Theory]
    [InlineData(10, 60)]
    [InlineData(500, 90)]
    [InlineData(0, 50)]
    public async Task A_property_holding_no_value_starts_from_the_initial_value(double delta, double expected)
    {
        Light(stored: null, max: 90);

        (await Adjust(delta, initial: 50)).Should().Be(expected);
        sent.Should().Equal(expected);
    }

    [Fact]
    public async Task The_initial_value_gives_way_to_a_stored_value()
    {
        Light(stored: 40);

        (await Adjust(5, initial: 70)).Should().Be(45d);
    }

    [Fact]
    public async Task The_initial_value_gives_way_to_a_commanded_value()
    {
        Light(stored: null);
        Log(60, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(1));

        (await Adjust(5, initial: 70)).Should().Be(65d);
    }

    [Theory]
    [InlineData(10, 8)]
    [InlineData(-10, 2)]
    public async Task A_channel_member_is_kept_in_the_range_its_channel_declares(double delta, double expected)
    {
        const string key = "appliance.channels[0].targetTemperature";
        SeedDevice(db, deviceId,
            new CanonicalContracts.ApplianceDevice(deviceId, "ext-fridge", "Fridge", true, Now, "refrigerator", "idle")
            {
                Channels = [new CanonicalContracts.ApplianceChannel(0, "Fridge") { TargetTemperature = 4 }],
            },
            Described(DeviceType.Appliance, new CapabilityAvailability("appliance.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, null, "Fridge") { Members = [new("targetTemperature", true, 2, 8, 1)] }],
            }));

        (await Adjust(delta, key: key)).Should().Be(expected);
        sent.Should().Equal(expected);
    }

    [Fact]
    public async Task A_negative_delta_lowers_the_value()
    {
        Light(stored: 40);

        (await Adjust(-15)).Should().Be(25d);
        sent.Should().Equal(25);
    }

    [Theory]
    [InlineData(500, 90)]
    [InlineData(-500, 10)]
    public async Task The_value_is_clamped_to_the_range_the_device_declares(double delta, double expected)
    {
        Light(stored: 40, min: 10, max: 90);

        (await Adjust(delta)).Should().Be(expected);
        sent.Should().Equal(expected);
    }

    [Theory]
    [InlineData(500, 70)]
    [InlineData(-500, 20)]
    public async Task Explicit_bounds_clamp_the_value(double delta, double expected)
    {
        Light(stored: 40, min: 10, max: 90);

        (await Adjust(delta, minimum: 20, maximum: 70)).Should().Be(expected);
    }

    [Theory]
    [InlineData(500, 90)]
    [InlineData(-500, 10)]
    public async Task Explicit_bounds_never_widen_the_declared_range(double delta, double expected)
    {
        Light(stored: 40, min: 10, max: 90);

        (await Adjust(delta, minimum: 1, maximum: 100)).Should().Be(expected);
    }

    [Fact]
    public async Task A_value_already_at_its_bound_sends_no_command_and_succeeds()
    {
        Light(stored: 90, max: 90);

        (await Adjust(5)).Should().Be(90d);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_zero_delta_sends_no_command()
    {
        Light(stored: 40);

        (await Adjust(0)).Should().Be(40d);
        sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(80.0, 20.0)]
    [InlineData(95.0, null)]
    public async Task A_minimum_above_the_maximum_fails_the_node(double minimum, double? maximum)
    {
        Light(stored: 40, max: 90);

        var act = () => Adjust(5, minimum, maximum);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Minimum*above Maximum*");
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_holding_no_value_and_no_recent_command_fails_the_node()
    {
        Light(stored: null);

        var act = () => Adjust(5);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*holds no value*");
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_id_naming_no_device_fails_as_not_found()
    {
        var act = () => Adjust(5);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_offline_device_fails_as_offline_even_with_a_recent_command()
    {
        Light();
        Log(60, CommandExecutionStatus.Accepted, TimeSpan.FromSeconds(1));
        var device = db.LogicalDevices.Include(d => d.Sources).Single(d => d.Id == deviceId);
        device.RecordSourceHealth(device.Sources.Single().Id, Reeve.Domain.Entities.SourceHealth.Offline, Now);
        db.SaveChanges();

        var act = () => Adjust(5);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceOffline);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_property_no_source_declares_fails_with_the_missing_capability_code()
    {
        SeedDevice(db, deviceId,
            new CanonicalContracts.LightDevice(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true),
            Described(DeviceType.Light, Present("light.isOn", CapabilityKind.Toggle)));

        var act = () => Adjust(5);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be("device.capability.missing");
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_target_that_is_not_a_number_is_refused_naming_the_port()
    {
        Light();

        var act = () => Adjust(1, key: "light.isOn");

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'Target'*");
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_command_fails_the_node_with_its_code()
    {
        Light();
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidDeviceCommandException("read only", "device.capability.controllability-lost"));

        var act = () => Adjust(5);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be("device.capability.controllability-lost");
    }

    private sealed class MovableClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = Now;
    }
}
