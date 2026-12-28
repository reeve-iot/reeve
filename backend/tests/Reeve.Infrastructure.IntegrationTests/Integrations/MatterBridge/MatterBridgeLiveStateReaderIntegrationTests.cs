using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.IntegrationTests.Integrations.MatterBridge;

[Collection("InfrastructureIntegration")]
public sealed class MatterBridgeLiveStateReaderIntegrationTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Probe_and_read_project_the_active_source_even_when_it_is_not_first()
    {
        var database = $"matter_reader_active_{Guid.NewGuid():N}";
        var deviceId = Guid.NewGuid();
        Guid activeSourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(database))
        {
            var instanceA = Guid.NewGuid();
            var instanceB = Guid.NewGuid();
            seed.SeedPluginInstance(instanceA);
            seed.SeedPluginInstance(instanceB);
            var sourceA = new DeviceSource(instanceA, "first", "Light", null, At);
            var sourceB = new DeviceSource(instanceB, "second", "Light", null, At);
            var logical = new LogicalDevice(deviceId, "Light", "Lamp", null, sourceA, At);
            logical.AttachSource(sourceB, At);
            logical.RecordSourceHealth(sourceA.Id, SourceHealth.Offline, At);
            logical.RecordSourceHealth(sourceB.Id, SourceHealth.Online, At);
            activeSourceId = sourceB.Id;
            seed.LogicalDevices.Add(logical);
            var canonical = new CanonicalContracts.LightDevice(Guid.NewGuid(), "second", "Lamp", true, At,
                IsOn: true, Brightness: null, ColorTemperature: null);
            var json = JsonSerializer.SerializeToDocument(canonical, JsonSerializerOptionsDefaults.CanonicalWire);
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(sourceA.Id, null, At, At,
                JsonDocument.Parse("{}")));
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(sourceB.Id, null, At, At, json));
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlAsync($"UPDATE core.device_current_states SET state_version = 13 WHERE device_source_id = {sourceB.Id}");
        }

        await using var provider = BuildProvider(
            TestDbContextFactory.ConnectionStringForTestDatabase(database),
            TestDbContextFactory.ConnectionStringForTestDatabase($"matter_reader_replica_{Guid.NewGuid():N}"));
        await using var scope = provider.CreateAsyncScope();
        var reader = new EfMatterBridgeLiveStateReader(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            new FakeLiveDeviceStates(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>()));

        var probe = (await reader.ProbeAsync([deviceId], CancellationToken.None)).Should().ContainKey(deviceId).WhoseValue;
        probe.SourceId.Should().Be(activeSourceId);
        probe.Version.Should().Be(13);
        probe.Online.Should().BeTrue();
        var state = (await reader.ReadAsync([deviceId], CancellationToken.None)).Should().ContainKey(deviceId).WhoseValue;
        state.SourceId.Should().Be(activeSourceId);
        state.StateVersion.Should().Be(13);
        state.Online.Should().BeTrue();
    }

    [Fact]
    public async Task Probe_reports_a_device_with_every_source_offline_as_offline_and_read_projects_nothing()
    {
        var database = $"matter_reader_offline_{Guid.NewGuid():N}";
        var deviceId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(database))
        {
            var instance = Guid.NewGuid();
            seed.SeedPluginInstance(instance);
            var source = new DeviceSource(instance, "only", "Light", null, At);
            var logical = new LogicalDevice(deviceId, "Light", "Lamp", null, source, At);
            logical.RecordSourceHealth(source.Id, SourceHealth.Offline, At);
            seed.LogicalDevices.Add(logical);
            var descriptor = new CanonicalContracts.CapabilityAvailabilityDescriptor(CanonicalContracts.DeviceType.Light,
                [new CanonicalContracts.CapabilityAvailability("light.isOn", CanonicalContracts.CapabilityKind.Toggle, true, "On")]);
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, At, At, JsonDocument.Parse("{}"),
                JsonSerializer.SerializeToDocument(descriptor, CanonicalContracts.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var provider = BuildProvider(
            TestDbContextFactory.ConnectionStringForTestDatabase(database),
            TestDbContextFactory.ConnectionStringForTestDatabase($"matter_reader_replica_{Guid.NewGuid():N}"));
        await using var scope = provider.CreateAsyncScope();
        var reader = new EfMatterBridgeLiveStateReader(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            new FakeLiveDeviceStates(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>()));

        var probe = (await reader.ProbeAsync([deviceId], CancellationToken.None)).Should().ContainKey(deviceId).WhoseValue;
        probe.Online.Should().BeFalse();
        (await reader.ReadAsync([deviceId], CancellationToken.None)).Should().NotContainKey(deviceId);
        var content = (await reader.ReadSnapshotContentAsync([deviceId], CancellationToken.None)).Should().ContainKey(deviceId).WhoseValue;
        content.Availability.Should().Be("Offline");
        content.CanonicalState.Should().BeNull();
        content.Descriptor!.Capabilities.Should().ContainSingle(c => c.Key == "light.isOn");
    }

    [Fact]
    public async Task Reader_uses_primary_context_when_a_distinct_read_replica_is_configured()
    {
        var primaryName = $"matter_reader_primary_{Guid.NewGuid():N}";
        var replicaName = $"matter_reader_replica_{Guid.NewGuid():N}";
        var deviceId = Guid.NewGuid();
        await using (var primary = await TestDbContextFactory.CreateAsync(primaryName))
        {
            var source = new DeviceSource(Guid.NewGuid(), "primary-only", "Light", null, At);
            var logical = new LogicalDevice(deviceId, "Light", "Primary lamp", null, source, At);
            primary.LogicalDevices.Add(logical);
            var canonical = new CanonicalContracts.LightDevice(Guid.NewGuid(), "primary-only", "Primary lamp", true, At,
                IsOn: true, Brightness: null, ColorTemperature: null);
            primary.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, At, At,
                JsonSerializer.SerializeToDocument(canonical, JsonSerializerOptionsDefaults.CanonicalWire)));
            await primary.SaveChangesAsync();
        }
        await using (var replica = await TestDbContextFactory.CreateAsync(replicaName)) { }

        await using var provider = BuildProvider(
            TestDbContextFactory.ConnectionStringForTestDatabase(primaryName),
            TestDbContextFactory.ConnectionStringForTestDatabase(replicaName));
        await using var scope = provider.CreateAsyncScope();
        var reader = new EfMatterBridgeLiveStateReader(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            new FakeLiveDeviceStates(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>()));

        (await reader.ProbeAsync([deviceId], CancellationToken.None)).Should().ContainKey(deviceId);
        (await reader.ReadAsync([deviceId], CancellationToken.None)).Should().ContainKey(deviceId);
    }

    [Fact]
    public async Task Snapshot_content_carries_each_devices_area_labels_from_the_primary_and_none_for_an_unlabelled_device()
    {
        var primaryName = $"matter_reader_labels_{Guid.NewGuid():N}";
        var replicaName = $"matter_reader_labels_replica_{Guid.NewGuid():N}";
        var labelled = Guid.NewGuid();
        var otherLabelled = Guid.NewGuid();
        var unlabelled = Guid.NewGuid();
        await using (var primary = await TestDbContextFactory.CreateAsync(primaryName))
        {
            var instance = Guid.NewGuid();
            primary.SeedPluginInstance(instance);
            var descriptor = new CanonicalContracts.CapabilityAvailabilityDescriptor(CanonicalContracts.DeviceType.Light,
                [new CanonicalContracts.CapabilityAvailability("light.isOn", CanonicalContracts.CapabilityKind.Toggle, true, "On")]);
            foreach (var (id, name) in new[] { (labelled, "Robot"), (otherLabelled, "Upstairs robot"), (unlabelled, "Lamp") })
            {
                var source = new DeviceSource(instance, $"src-{id:N}", "Vacuum", null, At);
                var logical = new LogicalDevice(id, "Vacuum", name, null, source, At);
                logical.RecordSourceHealth(source.Id, SourceHealth.Offline, At);
                primary.LogicalDevices.Add(logical);
                primary.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, At, At, JsonDocument.Parse("{}"),
                    JsonSerializer.SerializeToDocument(descriptor, CanonicalContracts.CapabilityDescriptorSerialization.Options)));
            }

            primary.DeviceAreaLabels.Add(new DeviceAreaLabel(labelled, "Kuchnia", "Kitchen"));
            primary.DeviceAreaLabels.Add(new DeviceAreaLabel(labelled, "Salon", "Lounge"));
            primary.DeviceAreaLabels.Add(new DeviceAreaLabel(otherLabelled, "Kuchnia", "Cooking room"));
            await primary.SaveChangesAsync();
        }
        await using (var replica = await TestDbContextFactory.CreateAsync(replicaName)) { }

        await using var provider = BuildProvider(
            TestDbContextFactory.ConnectionStringForTestDatabase(primaryName),
            TestDbContextFactory.ConnectionStringForTestDatabase(replicaName));
        await using var scope = provider.CreateAsyncScope();
        var reader = new EfMatterBridgeLiveStateReader(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            new FakeLiveDeviceStates(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>()));

        var content = await reader.ReadSnapshotContentAsync([labelled, otherLabelled, unlabelled], CancellationToken.None);

        content[labelled].AreaLabels.Should().Equal(new Dictionary<string, string> { ["Kuchnia"] = "Kitchen", ["Salon"] = "Lounge" });
        content[otherLabelled].AreaLabels.Should().Equal(new Dictionary<string, string> { ["Kuchnia"] = "Cooking room" });
        content[unlabelled].AreaLabels.Should().BeNull();
    }

    private static ServiceProvider BuildProvider(string primaryConnection, string replicaConnection)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(primaryConnection));
        services.AddDbContext<ReeveReadDbContext>(options => options.UseNpgsql(replicaConnection));
        return services.BuildServiceProvider();
    }
}
