using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintEntityResolverLookupTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid HomeId = Guid.NewGuid();

    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    private BlueprintEntityResolver Resolver() => new(_db);

    private static string Descriptor(params (string Key, int Kind)[] capabilities) =>
        JsonSerializer.Serialize(new
        {
            deviceType = 2,
            capabilities = capabilities.Select(c => new { key = c.Key, kind = c.Kind, controllable = true, label = c.Key }),
        });

    private async Task<Guid> SeedDeviceAsync(string[] capabilityKeys, params string?[] sourceDescriptors)
    {
        var sources = sourceDescriptors
            .Select((_, index) => new DeviceSource(Guid.NewGuid(), $"ext-{Guid.NewGuid():N}", "plug", null, Now))
            .ToList();
        var device = new LogicalDevice(Guid.NewGuid(), "plug", "Plug", null, sources[0], Now);
        foreach (var extra in sources.Skip(1))
        {
            device.AttachSource(extra, Now);
        }

        _db.LogicalDevices.Add(device);
        await _db.SaveChangesAsync();
        for (var i = 0; i < sources.Count; i++)
        {
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                sources[i].Id, null, Now, Now,
                capabilityDescriptorJson: sourceDescriptors[i] is null ? null : JsonDocument.Parse(sourceDescriptors[i]!)));
        }

        foreach (var key in capabilityKeys)
        {
            _db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, key, key, true, null));
        }

        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return device.Id;
    }

    [Fact]
    public async Task A_capability_takes_its_kind_from_the_descriptor_and_one_missing_from_it_has_no_kind()
    {
        var id = await SeedDeviceAsync(["power", "orphan"], Descriptor(("power", 0)));

        var result = await Resolver().GetDeviceCapabilitiesAsync(HomeId, new HashSet<Guid> { id });

        result[id]["power"].Should().Be(CapabilityKind.Toggle);
        result[id]["orphan"].Should().BeNull();
    }

    [Fact]
    public async Task Capabilities_declared_by_different_sources_of_one_device_are_all_resolved_with_keys_matched_ignoring_case()
    {
        var id = await SeedDeviceAsync(
            ["POWER", "voltage"],
            Descriptor(("power", 0), ("voltage", 2)),
            Descriptor(("Power", 5)));

        var result = await Resolver().GetDeviceCapabilitiesAsync(HomeId, new HashSet<Guid> { id });

        result[id]["power"].Should().BeOneOf(CapabilityKind.Toggle, CapabilityKind.Channel);
        result[id]["voltage"].Should().Be(CapabilityKind.Number);
    }

    [Fact]
    public async Task A_device_whose_sources_carry_no_descriptor_reports_every_capability_without_a_kind()
    {
        var id = await SeedDeviceAsync(["power", "voltage"], new string?[] { null });

        var result = await Resolver().GetDeviceCapabilitiesAsync(HomeId, new HashSet<Guid> { id });

        result[id].Values.Should().OnlyContain(kind => kind == null);
        result[id].Keys.Should().BeEquivalentTo(["power", "voltage"]);
    }

    [Fact]
    public async Task An_empty_request_returns_empty_results_for_devices_rooms_and_capabilities()
    {
        var none = new HashSet<Guid>();

        (await Resolver().GetDeviceCapabilitiesAsync(HomeId, none)).Should().BeEmpty();
        (await Resolver().GetDevicesByIdsAsync(HomeId, none)).Should().BeEmpty();
        (await Resolver().GetRoomsByIdsAsync(HomeId, none)).Should().BeEmpty();
    }

    [Fact]
    public async Task Devices_are_reported_by_id_with_their_type_and_unknown_ids_are_left_out()
    {
        var id = await SeedDeviceAsync(["power"], Descriptor(("power", 0)));

        var result = await Resolver().GetDevicesByIdsAsync(HomeId, new HashSet<Guid> { id, Guid.NewGuid() });

        result.Should().ContainSingle().Which.Value.DeviceType.Should().Be("plug");
    }

    [Fact]
    public async Task Rooms_are_reported_only_when_they_belong_to_the_requested_home()
    {
        var inHome = new Room(Guid.NewGuid(), HomeId, "Kitchen", 0, null, Now);
        var elsewhere = new Room(Guid.NewGuid(), Guid.NewGuid(), "Garage", 0, null, Now);
        _db.Rooms.AddRange(inHome, elsewhere);
        await _db.SaveChangesAsync();

        var result = await Resolver().GetRoomsByIdsAsync(HomeId, new HashSet<Guid> { inHome.Id, elsewhere.Id });

        result.Keys.Should().Equal(inHome.Id);
    }
}
