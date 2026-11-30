using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Application.Tests.Automations;

public sealed class PropertyTargetCheckTests
{
    private static readonly Guid Device = Guid.NewGuid();

    public static TheoryData<WorkflowValidationPhase> EveryPhase =>
        new(WorkflowValidationPhase.Save, WorkflowValidationPhase.Publish, WorkflowValidationPhase.Admission);

    private static PortTerm Term(string text) => PortTerm.Parse(text, PortTermGrammar.Document);

    private static IReadOnlyList<string> Codes(string key, string argument, WorkflowValidationPhase phase, DeviceType? device) =>
        [.. PropertyTargetCheck.Judge(new PropertyRef(Device, key), Term(argument), phase, device).Select(r => r.Code)];

    [Theory]
    [InlineData("light.isOn", "Boolean", DeviceType.Light)]
    [InlineData("light.brightness", "Number", DeviceType.Light)]
    [InlineData("light.effect", "String", DeviceType.Light)]
    [InlineData("climate.mode", "String", DeviceType.Climate)]
    [InlineData("lock.changedBy", "String", DeviceType.Lock)]
    [InlineData("vacuum.selectedAreas", "Collection<String>", DeviceType.Vacuum)]
    [InlineData("switch.channels[2].isOn", "Boolean", DeviceType.Switch)]
    [InlineData("outlet.channels[1].isOn", "Boolean", DeviceType.Outlet)]
    public void A_key_of_the_devices_type_giving_the_sites_term_passes_in_every_phase(string key, string argument, DeviceType type)
    {
        foreach (var phase in Enum.GetValues<WorkflowValidationPhase>())
            Codes(key, argument, phase, type).Should().BeEmpty();
    }

    [Theory]
    [InlineData("light.nope")]
    [InlineData("tuya.dp1")]
    [InlineData("light.color")]
    [InlineData("switch.channels")]
    [InlineData("scenecontroller.channels[1].isOn")]
    [InlineData("")]
    public void A_key_outside_the_catalogue_or_of_a_kind_giving_no_term_is_refused_in_every_phase_whatever_the_device(string key)
    {
        foreach (var phase in Enum.GetValues<WorkflowValidationPhase>())
        foreach (var device in new DeviceType?[] { DeviceType.Light, DeviceType.Unknown, null })
            Codes(key, "Boolean", phase, device).Should().Equal("property.key-not-in-catalogue");
    }

    [Theory]
    [MemberData(nameof(EveryPhase))]
    public void A_concrete_device_of_another_type_is_refused_as_not_in_its_catalogue(WorkflowValidationPhase phase)
    {
        Codes("light.isOn", "Boolean", phase, DeviceType.Switch).Should().Equal("property.key-not-in-catalogue");
        Codes("switch.channels[1].isOn", "Boolean", phase, DeviceType.Outlet).Should().Equal("property.key-not-in-catalogue");
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Publish)]
    public void An_unknown_device_is_refused_at_save_and_publish(WorkflowValidationPhase phase)
    {
        Codes("light.isOn", "Boolean", phase, DeviceType.Unknown).Should().Equal("device.type-unknown");
    }

    [Fact]
    public void An_unknown_device_passes_at_admission()
    {
        Codes("light.isOn", "Boolean", WorkflowValidationPhase.Admission, DeviceType.Unknown).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryPhase))]
    public void A_missing_or_retired_device_passes(WorkflowValidationPhase phase)
    {
        Codes("light.isOn", "Boolean", phase, null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("light.isOn", "Number")]
    [InlineData("light.brightness", "Boolean")]
    [InlineData("light.effect", "Collection<String>")]
    [InlineData("vacuum.selectedAreas", "String")]
    [InlineData("switch.channels[1].isOn", "String")]
    public void A_key_whose_term_is_not_the_sites_is_a_type_mismatch_in_every_phase_whatever_the_device(string key, string argument)
    {
        foreach (var phase in Enum.GetValues<WorkflowValidationPhase>())
            Codes(key, argument, phase, null).Should().Equal("property.type-mismatch");
    }

    [Fact]
    public void A_wrong_device_type_and_a_wrong_term_are_both_reported()
    {
        Codes("light.isOn", "Number", WorkflowValidationPhase.Admission, DeviceType.Switch)
            .Should().BeEquivalentTo("property.key-not-in-catalogue", "property.type-mismatch");
        Codes("light.isOn", "Number", WorkflowValidationPhase.Save, DeviceType.Unknown)
            .Should().BeEquivalentTo("device.type-unknown", "property.type-mismatch");
    }

    [Fact]
    public async Task Every_site_is_judged_with_one_read_of_the_devices_it_names()
    {
        var devices = new PropertyTargetDeviceTypesDouble();
        var light = devices.Add(DeviceType.Light);
        var unknown = devices.Add(DeviceType.Unknown);
        var missing = Guid.NewGuid();
        PropertyTargetSite<string>[] sites =
        [
            new("a", new PropertyRef(light, "light.isOn"), Term("Boolean")),
            new("b", new PropertyRef(light, "light.brightness"), Term("Boolean")),
            new("c", new PropertyRef(unknown, "light.isOn"), Term("Boolean")),
            new("d", new PropertyRef(missing, "light.isOn"), Term("Boolean")),
        ];

        var refused = await PropertyTargetCheck.JudgeAsync(sites, WorkflowValidationPhase.Publish, devices, CancellationToken.None);

        refused.Select(r => (r.Site, r.Refusal.Code)).Should().BeEquivalentTo(new[]
        {
            ("b", "property.type-mismatch"),
            ("c", "device.type-unknown"),
        });
        devices.Reads.Should().ContainSingle().Which.Should().BeEquivalentTo(new[] { light, unknown, missing });
    }

    [Fact]
    public async Task No_site_reads_no_device()
    {
        var devices = new PropertyTargetDeviceTypesDouble();

        (await PropertyTargetCheck.JudgeAsync<string>([], WorkflowValidationPhase.Save, devices, CancellationToken.None))
            .Should().BeEmpty();
        devices.Reads.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Property<Boolean>", "Boolean", false)]
    [InlineData("Property<Collection<String>>?", "Collection<String>", true)]
    public void A_stored_property_term_gives_its_argument_and_nullability(string term, string argument, bool nullable)
    {
        PropertyTargetCheck.TryReadSiteTerm(term, out var read, out var isNullable, out var channel).Should().BeTrue();
        read.Should().Be(Term(argument));
        isNullable.Should().Be(nullable);
        channel.Should().BeNull();
    }

    [Theory]
    [InlineData("Boolean")]
    [InlineData("Collection<Boolean>")]
    [InlineData("Property<")]
    [InlineData(null)]
    public void Any_other_term_is_no_property_site(string? term)
    {
        PropertyTargetCheck.TryReadSiteTerm(term, out _, out _, out _).Should().BeFalse();
    }
}
