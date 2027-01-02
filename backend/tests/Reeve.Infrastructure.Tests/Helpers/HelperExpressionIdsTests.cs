using AwesomeAssertions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperExpressionIdsTests
{
    private static readonly Guid From = Guid.Parse("66666666-0000-0000-0000-00000000000a");
    private static readonly Guid To = Guid.Parse("66666666-0000-0000-0000-00000000000b");

    private static string Replaced(string body) => HelperExpressionIds.ReplaceDevice(body, From, To);

    [Fact]
    public void Every_device_reference_by_the_id_takes_the_new_one()
    {
        var from = From.ToString("N");
        var to = To.ToString("N");

        Replaced($"${{device.{from}.light.isOn}} && jsonPath(${{deviceRaw.{from.ToUpperInvariant()}}}, \"$.v\") > ${{device.{from}.sensor.temperature}}")
            .Should().Be($"${{device.{to}.light.isOn}} && jsonPath(${{deviceRaw.{to}}}, \"$.v\") > ${{device.{to}.sensor.temperature}}");
        Replaced($"${{deviceRaw.{from}[0]}}").Should().Be($"${{deviceRaw.{to}[0]}}");
        Replaced($"${{deviceRaw.{from}.v}}").Should().Be($"${{deviceRaw.{to}.v}}");
    }

    [Theory]
    [InlineData("concat(\"device.{0}.light.isOn\", \"${{device.{0}.light.isOn}}\")")]
    [InlineData("${{helper.{0}}} && ${{helper.device.{0}}}")]
    [InlineData("${{device.{0}0.light.isOn}} && ${{device.x{0}.light.isOn}} && ${{device. {0}.light.isOn}}")]
    [InlineData("${{device.Lamp.light.isOn}}")]
    public void Anything_but_a_whole_device_id_segment_of_a_reference_stays(string template)
    {
        var body = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, From.ToString("N"));

        Replaced(body).Should().Be(body);
    }

    private static readonly Guid Kitchen = Guid.Parse("66666666-0000-0000-0000-00000000000c");
    private static readonly Guid Twin = Guid.Parse("66666666-0000-0000-0000-00000000000d");
    private static readonly Guid Hidden = Guid.Parse("66666666-0000-0000-0000-00000000000e");
    private static readonly Guid Timer = Guid.Parse("66666666-0000-0000-0000-00000000000f");

    private static readonly Guid Vacation = Guid.Parse("66666666-0000-0000-0000-000000000010");

    private static HelperExpressionStorage Stored(string body, params (Guid Id, string Name)[] shown)
    {
        (Guid Id, string Name)[] visible = shown.Length == 0 ? [(Kitchen, "Kitchen")] : shown;
        var ids = visible.Select(device => device.Id).ToHashSet();
        return HelperExpressionIds.Store(body, HelperExpressionIds.NameUses(body), new HelperStorageDevices(
            new HashSet<Guid>(ids) { Hidden },
            ids,
            visible.ToLookup(device => device.Id, device => device.Name).ToDictionary(group => group.Key, group => group.First())
                .ToLookup(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal),
            new[] { (Device: Kitchen, Name: "timer", Id: Timer) }.ToLookup(helper => (helper.Device, helper.Name), helper => helper.Id),
            new Dictionary<string, Guid>(StringComparer.Ordinal) { ["vacation"] = Vacation }));
    }

    [Fact]
    public void Names_are_stored_as_ids_and_everything_else_stays_as_written()
    {
        var kitchen = Kitchen.ToString("N");

        Stored("concat(\"${device.Kitchen.x}\", ${device.Kitchen.sensor.temperature}) + ${deviceRaw.Kitchen[0]} + ${helper.Kitchen.timer} + ${helper.vacation} + ${helper.unknown}")
            .Should().BeOfType<HelperExpressionStorage.Stored>().Which.Body.Should().Be(
                $"concat(\"${{device.Kitchen.x}}\", ${{device.{kitchen}.sensor.temperature}}) + ${{deviceRaw.{kitchen}[0]}} + ${{helper.{Timer:N}}} + ${{helper.{Vacation:N}}} + ${{helper.unknown}}");
    }

    [Fact]
    public void A_name_with_a_space_is_one_segment()
    {
        Stored("${deviceRaw.Big lamp}", (Kitchen, "Big lamp"))
            .Should().BeOfType<HelperExpressionStorage.Stored>().Which.Body.Should().Be($"${{deviceRaw.{Kitchen:N}}}");
    }

    [Theory]
    [InlineData("${device.Nowhere.light.isOn}", "Nowhere", null, HelperNameFault.None)]
    [InlineData("${helper.Kitchen.missing}", "Kitchen", "missing", HelperNameFault.None)]
    [InlineData("${helper.Nowhere.timer}", "Nowhere", "timer", HelperNameFault.None)]
    public void A_name_that_leads_nowhere_is_refused(string body, string device, string? helper, HelperNameFault fault)
    {
        Stored(body).Should().Be(new HelperExpressionStorage.Refused(
            new HelperNamedReference(device, helper), fault, body.IndexOf(device, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_name_two_devices_share_is_refused()
    {
        Stored("${deviceRaw.Lamp}", (Kitchen, "Lamp"), (Twin, "Lamp"))
            .Should().Be(new HelperExpressionStorage.Refused(new HelperNamedReference("Lamp", null), HelperNameFault.Several, "${deviceRaw.".Length));
    }

    [Fact]
    public void A_helper_of_a_device_the_caller_cannot_see_is_refused_like_one_of_no_device()
    {
        var hidden = Hidden.ToString("N");

        Stored($"${{helper.{hidden}.timer}}")
            .Should().Be(new HelperExpressionStorage.Refused(new HelperNamedReference(hidden, "timer"), HelperNameFault.None, "${helper.".Length));
        Stored($"${{deviceRaw.{hidden}}}").Should().Be(new HelperExpressionStorage.Stored($"${{deviceRaw.{hidden}}}"));
    }

    [Fact]
    public void A_position_in_the_stored_text_leads_back_to_the_typed_text()
    {
        const string typed = "${device.Kitchen.light.isOn} && ${helper.Kitchen.timer} > 1";
        var stored = (HelperExpressionStorage.Stored)Stored(typed);

        int Typed(string part) => stored.TypedPosition(stored.Body.IndexOf(part, StringComparison.Ordinal));

        stored.TypedPosition(0).Should().Be(0);
        Typed(Kitchen.ToString("N")[5..]).Should().Be(typed.IndexOf("Kitchen", StringComparison.Ordinal));
        Typed(".light").Should().Be(typed.IndexOf(".light", StringComparison.Ordinal));
        Typed(Timer.ToString("N")).Should().Be(typed.IndexOf("Kitchen.timer", StringComparison.Ordinal));
        Typed("> 1").Should().Be(typed.IndexOf("> 1", StringComparison.Ordinal));
    }
}

