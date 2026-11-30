using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Application.Tests.Automations;

public sealed class DeviceSubtypeCheckTests
{
    private static readonly Guid Device = Guid.NewGuid();

    private static string? Code(WorkflowValidationPhase phase, DeviceType required, DeviceType? live) =>
        DeviceSubtypeCheck.Judge(Device, required, phase, live)?.Code;

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Publish)]
    [InlineData(WorkflowValidationPhase.Admission)]
    public void A_device_of_the_required_type_passes_and_one_of_another_type_is_a_mismatch_in_every_phase(WorkflowValidationPhase phase)
    {
        Code(phase, DeviceType.Light, DeviceType.Light).Should().BeNull();
        Code(phase, DeviceType.Light, DeviceType.Switch).Should().Be("device.type-mismatch");
        Code(phase, DeviceType.Switch, DeviceType.Light).Should().Be("device.type-mismatch");
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save, "device.type-unknown")]
    [InlineData(WorkflowValidationPhase.Publish, "device.type-unknown")]
    [InlineData(WorkflowValidationPhase.Admission, null)]
    public void An_unknown_device_is_refused_before_a_start_and_passes_at_admission(WorkflowValidationPhase phase, string? code)
    {
        Code(phase, DeviceType.Light, DeviceType.Unknown).Should().Be(code);
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Publish)]
    [InlineData(WorkflowValidationPhase.Admission)]
    public void A_device_that_does_not_exist_or_is_retired_passes_in_every_phase(WorkflowValidationPhase phase)
    {
        Code(phase, DeviceType.Light, null).Should().BeNull();
    }

    [Fact]
    public void The_message_names_the_device_its_type_and_the_subtype()
    {
        var message = DeviceSubtypeCheck.Judge(Device, DeviceType.Light, WorkflowValidationPhase.Save, DeviceType.Switch)!.Message;

        message.Should().Contain($"{Device:D}").And.Contain("Switch").And.Contain("LightDevice");
    }

    [Theory]
    [InlineData("LightDevice", DeviceType.Light)]
    [InlineData("LightDevice?", DeviceType.Light)]
    [InlineData("Collection<LightDevice>", DeviceType.Light)]
    [InlineData("Collection<LightDevice>?", DeviceType.Light)]
    [InlineData("Collection<LightDevice?>", DeviceType.Light)]
    [InlineData("Collection<Collection<LightDevice>>", DeviceType.Light)]
    [InlineData("Collection<Collection<Collection<SwitchDevice?>>>?", DeviceType.Switch)]
    [InlineData("SmokeCoDetectorDevice", DeviceType.SmokeCoDetector)]
    [InlineData("AlarmControlPanelDevice", DeviceType.AlarmControlPanel)]
    [InlineData("CameraDevice", DeviceType.Camera)]
    public void A_stored_subtype_term_demands_its_device_type(string term, DeviceType required)
    {
        DeviceSubtypeCheck.TryReadSiteTerm(term, out var read).Should().BeTrue();

        read.Should().Be(required);
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("Device?")]
    [InlineData("UnknownDevice")]
    [InlineData("lightdevice")]
    [InlineData("LightDevice??")]
    [InlineData("Collection<Collection<Device>>")]
    [InlineData("FooDevice")]
    [InlineData("Property<Boolean>")]
    [InlineData("String")]
    [InlineData("LightDevice<")]
    [InlineData(null)]
    public void Any_other_term_is_no_subtype_site(string? term)
    {
        DeviceSubtypeCheck.TryReadSiteTerm(term, out _).Should().BeFalse();
    }

    [Fact]
    public void A_subtype_atom_exists_for_every_concrete_type_and_none_for_unknown()
    {
        DeviceSubtypes.Types.Should().BeEquivalentTo(Enum.GetValues<DeviceType>().Where(t => t != DeviceType.Unknown));
        DeviceSubtypes.Types.Should().NotBeEmpty().And.OnlyContain(type => DeviceSubtypes.NameOf(type).EndsWith("Device", StringComparison.Ordinal));
        var unknown = () => DeviceSubtypes.NameOf(DeviceType.Unknown);

        unknown.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void A_literal_is_one_id_string_null_or_a_list_of_those_and_nothing_else()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        DeviceSubtypeCheck.TryReadIds(Json($"\"{a:D}\""), out var one).Should().BeTrue();
        DeviceSubtypeCheck.TryReadIds(Json("null"), out var none).Should().BeTrue();
        DeviceSubtypeCheck.TryReadIds(Json($"[\"{a:D}\",\"{b:D}\"]"), out var many).Should().BeTrue();

        one.Should().Equal(a);
        none.Should().BeEmpty();
        many.Should().Equal(a, b);
        foreach (var unreadable in new[] { "7", "true", "{}", "\"not-an-id\"", $"\"{{{a:D}}}\"", "[7]", $"[[\"{a:D}\", 7]]" })
            DeviceSubtypeCheck.TryReadIds(Json(unreadable), out _).Should().BeFalse(unreadable);
    }

    [Fact]
    public void A_nested_collection_literal_is_read_member_by_member_at_any_depth()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        DeviceSubtypeCheck.TryReadIds(Json($"[[\"{a:D}\",null],[[\"{b:D}\"],[]],\"{c:D}\"]"), out var all).Should().BeTrue();

        all.Should().Equal(a, b, c);
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Publish)]
    [InlineData(WorkflowValidationPhase.Admission)]
    public void A_member_of_another_type_in_a_nested_collection_is_the_same_mismatch_as_at_one_level(WorkflowValidationPhase phase)
    {
        var lamp = Guid.NewGuid();
        var wall = Guid.NewGuid();
        DeviceSubtypeCheck.TryReadSiteTerm("Collection<Collection<LightDevice>>", out var required).Should().BeTrue();
        DeviceSubtypeCheck.TryReadIds(Json($"[[\"{lamp:D}\"],[\"{wall:D}\"]]"), out var ids).Should().BeTrue();
        var types = new Dictionary<Guid, DeviceType> { [lamp] = DeviceType.Light, [wall] = DeviceType.Switch };

        var refused = DeviceSubtypeCheck.Judge([.. ids.Select(id => new DeviceSubtypeSite<string>("Groups", id, required))], phase, types);

        refused.Select(r => (r.Site, r.Refusal.Code)).Should().Equal(("Groups", "device.type-mismatch"));
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
}
