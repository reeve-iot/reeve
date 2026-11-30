using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class UtilityMeterFindingScanTests
{
    private const string MeterType = "utility-meter";
    private static readonly DateTimeOffset Now = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    private sealed record Stage(ReeveDbContext Db, DeviceModelRevalidator Revalidator, UtilityMeterService Meters, Guid DeviceId, Guid SourceId)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<Stage> ArrangeAsync(string test, params CapabilityAvailability[] declared)
    {
        var db = await TestDbContextFactory.CreateAsync($"{test}-{Guid.NewGuid():N}");
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, $"source-{Guid.NewGuid():N}", "Sensor", "test", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Mains plug", null, source, Now);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now, capabilityDescriptorJson: Descriptor(declared)));
        await db.SaveChangesAsync();

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var revalidator = new DeviceModelRevalidator(new EfDeviceModelFindingStore(db), [new UtilityMeterReferenceSource(db)], clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), NullLogger<DeviceModelRevalidator>.Instance, Substitute.For<IDeviceModelAlerts>());
        var meters = new UtilityMeterService(db, clock, TestAccessContexts.Create(db), revalidator,
            new PluginDeletionMeterSourceGuard(db, new Lazy<Reeve.Cluster.IClusterSlots>(() => Substitute.For<Reeve.Cluster.IClusterSlots>())));
        return new Stage(db, revalidator, meters, device.Id, source.Id);
    }

    private static JsonDocument Descriptor(params CapabilityAvailability[] declared) =>
        JsonSerializer.SerializeToDocument(new CapabilityAvailabilityDescriptor(DeviceType.Sensor, declared), CapabilityDescriptorSerialization.Options);

    private static CapabilityAvailability Energy(string unit) => new("sensor.energy", CapabilityKind.Number, false, "Energy", Unit: unit);

    private static CreateUtilityMeterRequest Create(Guid device, string property, string unit) =>
        new("Mains", "Electricity", device, property, unit, "CumulativeCounter", null, null, true, null);

    private static UpdateUtilityMeterRequest Update(Guid device, string property, string unit) =>
        new("Mains", "Electricity", device, property, unit, "CumulativeCounter", null, null, true, null);

    private static Task<List<DeviceModelFinding>> OpenFindings(Stage stage) =>
        stage.Db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ObjectType == MeterType && finding.ClearedAtUtc == null).ToListAsync();

    private static async Task Redeclare(Stage stage, params CapabilityAvailability[] declared)
    {
        var state = await stage.Db.DeviceCurrentStates.SingleAsync(item => item.DeviceSourceId == stage.SourceId);
        state.UpdateCapabilityDescriptor(Descriptor(declared), Now);
        await stage.Db.SaveChangesAsync();
    }

    private static Task Rescan(Stage stage) =>
        stage.Revalidator.RevalidateDeviceAsync(stage.DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

    [Fact]
    public async Task A_meter_naming_a_metric_no_source_declares_gets_capability_missing_and_the_finding_clears_when_a_source_declares_it_again()
    {
        await using var stage = await ArrangeAsync(nameof(A_meter_naming_a_metric_no_source_declares_gets_capability_missing_and_the_finding_clears_when_a_source_declares_it_again));
        var meter = await stage.Meters.CreateMeterAsync(Guid.NewGuid(), Create(stage.DeviceId, "sensor.energy", "Wh"));

        var open = (await OpenFindings(stage)).Should().ContainSingle().Which;
        (open.ObjectId, open.DeviceId, open.Code).Should().Be((meter.Id, stage.DeviceId, "device.capability.missing"));

        await Redeclare(stage, Energy("watt_hour"));
        await Rescan(stage);

        (await OpenFindings(stage)).Should().BeEmpty();
    }

    [Fact]
    public async Task Editing_the_metric_to_a_vendor_name_or_deleting_the_meter_clears_the_finding()
    {
        await using var stage = await ArrangeAsync(nameof(Editing_the_metric_to_a_vendor_name_or_deleting_the_meter_clears_the_finding));
        var meter = await stage.Meters.CreateMeterAsync(Guid.NewGuid(), Create(stage.DeviceId, "sensor.energy", "Wh"));
        (await OpenFindings(stage)).Should().ContainSingle();

        await stage.Meters.UpdateMeterAsync(Guid.NewGuid(), meter.Id, Update(stage.DeviceId, "energy_import", "Wh"));
        (await OpenFindings(stage)).Should().BeEmpty("a vendor metric name is not scanned");

        await stage.Meters.UpdateMeterAsync(Guid.NewGuid(), meter.Id, Update(stage.DeviceId, "sensor.energy", "Wh"));
        (await OpenFindings(stage)).Should().ContainSingle();

        await stage.Meters.DeleteMeterAsync(Guid.NewGuid(), meter.Id);
        (await OpenFindings(stage)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_meter_whose_metric_changed_unit_gets_value_domain_changed_until_it_is_saved_with_the_new_unit()
    {
        await using var stage = await ArrangeAsync(nameof(A_meter_whose_metric_changed_unit_gets_value_domain_changed_until_it_is_saved_with_the_new_unit), Energy("watt_hour"));
        var meter = await stage.Meters.CreateMeterAsync(Guid.NewGuid(), Create(stage.DeviceId, "sensor.energy", "Wh"));
        (await OpenFindings(stage)).Should().BeEmpty("Wh spells watt_hour");

        await Redeclare(stage, Energy("kilowatt_hour"));
        await Rescan(stage);
        (await OpenFindings(stage)).Should().ContainSingle().Which.Code.Should().Be("device.capability.value-domain-changed");

        await stage.Meters.UpdateMeterAsync(Guid.NewGuid(), meter.Id, Update(stage.DeviceId, "sensor.energy", "kWh"));
        (await OpenFindings(stage)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_meter_on_a_retired_device_gets_device_replaced_even_for_a_vendor_metric_and_deleting_it_clears_the_finding()
    {
        await using var stage = await ArrangeAsync(nameof(A_meter_on_a_retired_device_gets_device_replaced_even_for_a_vendor_metric_and_deleting_it_clears_the_finding), Energy("watt_hour"));
        var canonical = await stage.Meters.CreateMeterAsync(Guid.NewGuid(), Create(stage.DeviceId, "sensor.energy", "Wh"));
        var vendor = await stage.Meters.CreateMeterAsync(Guid.NewGuid(), Create(stage.DeviceId, "energy_import", "kWh"));
        var device = await stage.Db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == stage.DeviceId);
        var result = LogicalDevice.RehomeSource(device, stage.SourceId, "Light", null, Guid.NewGuid(), Now.AddMinutes(1));
        stage.Db.LogicalDevices.Add(result.Target);
        await stage.Db.SaveChangesAsync();

        await Rescan(stage);

        var open = await OpenFindings(stage);
        open.Select(finding => (finding.ObjectId, finding.Code)).Should().BeEquivalentTo(
            [(canonical.Id, "device.replaced"), (vendor.Id, "device.replaced")]);

        await stage.Meters.DeleteMeterAsync(Guid.NewGuid(), vendor.Id);
        (await OpenFindings(stage)).Should().ContainSingle().Which.ObjectId.Should().Be(canonical.Id);
    }
}
