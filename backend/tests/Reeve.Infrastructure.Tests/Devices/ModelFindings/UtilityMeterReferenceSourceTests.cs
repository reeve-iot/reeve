using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class UtilityMeterReferenceSourceTests
{
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly IReadOnlyDictionary<Guid, string> Sensor = new Dictionary<Guid, string> { [DeviceId] = "Sensor" };

    private static UtilityMeter Meter(string property, string unit = "Wh") => new(Guid.NewGuid(), "Meter", UtilityType.Electricity, DeviceId,
        property, unit, MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);

    private static CapabilityAvailability Energy(string? unit) =>
        new("sensor.energy", CapabilityKind.Number, false, "Energy", Unit: unit);

    private static IReadOnlyList<DeviceModelFindingProposal> Scan(IReadOnlyList<DeviceReference> references, params CapabilityAvailability[] declared) =>
        StoredValueScan.Of(references, DeviceType.Sensor, declared);

    [Fact]
    public void A_canonical_metric_is_a_read_of_the_meters_own_object_and_a_vendor_name_only_names_the_device()
    {
        var canonical = Meter("sensor.energy");
        var vendor = Meter("energy_import");

        var references = UtilityMeterReferenceSource.Canonical([canonical, vendor], Sensor);

        references.Single(r => r.ObjectId == canonical.Id).Should().Match<DeviceReference>(r =>
            r.ObjectType == "utility-meter" && r.Kind == DeviceReferenceKind.StateRead && r.CapabilityKey == "sensor.energy");
        references.Single(r => r.ObjectId == vendor.Id).Should().Match<DeviceReference>(r =>
            r.Kind == DeviceReferenceKind.Device && r.CapabilityKey == null);
    }

    [Fact]
    public void A_vendor_metric_raises_nothing_on_an_active_device_but_device_replaced_on_a_retired_one()
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("energy_import")], Sensor);

        Scan(references).Should().BeEmpty();
        var retired = new DeviceModelScanInput([], new Dictionary<ChannelRenumberKey, int?>(), new DeviceRetirement(true));
        DeviceModelRevalidator.EvaluateReferences(retired, references, RevalidationMode.Structural, ScanScope.Complete)
            .Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
    }

    [Fact]
    public void A_canonical_metric_on_a_retired_device_gets_device_replaced()
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy")], Sensor);
        var retired = new DeviceModelScanInput([], new Dictionary<ChannelRenumberKey, int?>(), new DeviceRetirement(true));

        var finding = DeviceModelRevalidator.EvaluateReferences(retired, references, RevalidationMode.Structural, ScanScope.Complete)
            .Findings.Should().ContainSingle().Which;

        finding.Code.Should().Be("device.replaced");
        finding.Reference.ObjectType.Should().Be("utility-meter");
    }

    [Fact]
    public void A_channel_key_or_a_device_of_unknown_type_is_never_scanned_as_a_metric()
    {
        var channel = UtilityMeterReferenceSource.Canonical([Meter("switch.channels[1].isOn")], new Dictionary<Guid, string> { [DeviceId] = "Switch" });
        var unknown = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy")], new Dictionary<Guid, string> { [DeviceId] = "Unknown" });

        channel.Concat(unknown).Should().NotBeEmpty().And.OnlyContain(r => r.Kind == DeviceReferenceKind.Device);
    }

    [Fact]
    public void A_metric_no_source_declares_any_more_raises_capability_missing_on_the_meter()
    {
        var meter = Meter("sensor.energy");
        var references = UtilityMeterReferenceSource.Canonical([meter], Sensor);

        var finding = Scan(references).Should().ContainSingle().Which;

        finding.Code.Should().Be("device.capability.missing");
        (finding.Reference.ObjectType, finding.Reference.ObjectId).Should().Be(("utility-meter", meter.Id));
    }

    [Fact]
    public void A_metric_that_changed_kind_raises_capability_kind_changed()
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy")], Sensor);

        Scan(references, new CapabilityAvailability("sensor.energy", CapabilityKind.Toggle, false, "Energy"))
            .Should().ContainSingle().Which.Code.Should().Be("device.capability.kind-changed");
    }

    [Fact]
    public void A_meter_whose_unit_differs_from_the_declared_one_raises_value_domain_changed_naming_both_units()
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", "kWh")], Sensor);

        var finding = Scan(references, Energy("watt_hour")).Should().ContainSingle().Which;

        finding.Code.Should().Be("device.capability.value-domain-changed");
        finding.Message.Should().Contain("'kWh'").And.Contain("'watt_hour'").And.NotContain("no longer");
    }

    [Theory]
    [InlineData("celsius")]
    [InlineData("watthour")]
    [InlineData("kilowatt")]
    public void A_known_meter_unit_against_a_declared_unit_outside_the_meters_table_is_a_changed_unit(string declared)
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", "Wh")], Sensor);

        Scan(references, Energy(declared)).Should().ContainSingle().Which.Code.Should().Be("device.capability.value-domain-changed");
    }

    [Theory]
    [InlineData("Wh", "kilowatt_hour")]
    [InlineData("kWh", "watt_hour")]
    [InlineData("L", "cubic_meter")]
    [InlineData("W", "watt_hour")]
    public void A_different_scale_or_quantity_is_a_changed_unit(string meterUnit, string declared)
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", meterUnit)], Sensor);

        Scan(references, Energy(declared)).Should().ContainSingle().Which.Code.Should().Be("device.capability.value-domain-changed");
    }

    [Fact]
    public void A_unit_the_scan_calls_the_same_is_one_the_consumption_calculation_converts_alike()
    {
        MeterScale.Of(Reeve.Domain.Entities.MeasurementKind.CumulativeCounter, "m\u00B3").Supported.Should().BeFalse();
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", "m\u00B3")], Sensor);

        Scan(references, Energy("kilowatt_hour")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Wh", "watt_hour")]
    [InlineData("watt_hour", "watt_hour")]
    [InlineData("WH", "watt_hour")]
    [InlineData("kWh", "kilowatt_hour")]
    public void A_unit_spelled_another_way_is_not_a_changed_unit(string meterUnit, string declared)
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", meterUnit)], Sensor);

        Scan(references, Energy(declared)).Should().BeEmpty();
    }

    [Fact]
    public void A_source_that_declares_no_unit_anywhere_is_not_a_changed_unit()
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", "Wh")], Sensor);

        Scan(references, Energy(null)).Should().BeEmpty("the catalogue unit watt_hour fills in and Wh spells it");
    }

    [Fact]
    public void A_unit_the_meter_cannot_convert_is_left_unjudged()
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", "joules")], Sensor);

        Scan(references, Energy("kilowatt_hour")).Should().BeEmpty();
    }

    [Fact]
    public void A_meter_whose_unit_still_matches_the_declared_one_raises_nothing()
    {
        var references = UtilityMeterReferenceSource.Canonical([Meter("sensor.energy", "Wh")], Sensor);

        Scan(references, Energy("watt_hour")).Should().BeEmpty();
    }
}
