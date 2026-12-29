using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Devices.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class RecentCommandedValueTests
{
    private const string Brightness = "light.brightness";
    private const string Temperature = "light.colorTemperature";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_first_command_naming_the_key_wins()
    {
        var value = RecentCommandedValue.Of(
            [Command(Temperature, 3000), Command(Brightness, 60), Command(Brightness, 80)], Brightness);

        value!.NumberValue.Should().Be(60);
    }

    [Fact]
    public void A_newer_superseding_key_is_answered_instead_of_an_older_value()
    {
        var value = RecentCommandedValue.Of(
            [Command(Temperature, 3000), Command(Brightness, 60)], Brightness, Temperature);

        value!.Key.Should().Be(Temperature);
    }

    [Fact]
    public void No_command_naming_the_key_answers_nothing()
    {
        RecentCommandedValue.Of([Command(Temperature, 3000)], Brightness).Should().BeNull();
    }

    private static AcceptedDeviceCommand Command(string key, double value) => new(
        JsonSerializer.Serialize(new[] { DeviceCommandValue.Number(key, value) }, JsonSerializerOptions.Web), Now);
}
