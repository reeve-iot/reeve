using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructurePluginDeviceMetadataScopeTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid Me = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = new("00000000-0000-0000-0000-000000000002");
    private static readonly Guid OwnSensor = new("00000000-0000-0000-0000-000000000003");
    private static readonly Guid OtherClimate = new("00000000-0000-0000-0000-000000000004");
    private static readonly Guid OtherLock = new("00000000-0000-0000-0000-000000000005");

    public static TheoryData<Guid, bool> Devices => new()
    {
        { OwnSensor, true },
        { OtherClimate, true },
        { OtherLock, false },
    };

    [Fact]
    public async Task A_write_or_clear_reaches_only_a_device_the_plugin_owns()
    {
        var world = await WorldAsync();
        using var doc = JsonDocument.Parse("""{"zone":"hall"}""");

        await world.Metadata.SetAsync(OwnSensor, doc, CancellationToken.None);
        await world.Metadata.DeleteAsync(OwnSensor, CancellationToken.None);

        world.Store.Written.Should().ContainSingle().Which.Should().Be(OwnSensor);
        world.Store.Cleared.Should().ContainSingle().Which.Should().Be(OwnSensor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_granted_type_device_or_an_unseen_device_is_read_only_for_the_plugin(bool grantedType)
    {
        var world = await WorldAsync();
        var deviceId = grantedType ? OtherClimate : OtherLock;
        using var doc = JsonDocument.Parse("""{"zone":"hall"}""");

        var set = () => world.Metadata.SetAsync(deviceId, doc, CancellationToken.None);
        var delete = () => world.Metadata.DeleteAsync(deviceId, CancellationToken.None);

        await set.Should().ThrowAsync<PluginPermissionDeniedException>();
        await delete.Should().ThrowAsync<PluginPermissionDeniedException>();
        world.Store.Written.Should().BeEmpty();
        world.Store.Cleared.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Devices))]
    public async Task A_read_returns_metadata_only_for_a_device_the_grant_lets_the_plugin_see(Guid deviceId, bool visible)
    {
        var world = await WorldAsync();

        var single = await world.Metadata.GetAsync(deviceId, CancellationToken.None);
        var all = await world.Metadata.GetAllAsync(CancellationToken.None);

        (single is not null).Should().Be(visible);
        all.ContainsKey(deviceId).Should().Be(visible);
    }

    [Fact]
    public async Task A_plugin_write_never_carries_the_owner_exposure_flag()
    {
        var world = await WorldAsync();
        using var doc = JsonDocument.Parse("""{"zone":"hall","isExposed":true}""");

        await world.Metadata.SetAsync(OwnSensor, doc, CancellationToken.None);

        using var written = JsonDocument.Parse(world.Store.WrittenJson.Single()!);
        written.RootElement.TryGetProperty(DeviceExposureMetadataKeys.ExposedKey, out _).Should().BeFalse();
        written.RootElement.GetProperty("zone").GetString().Should().Be("hall");
    }

    private static async Task<(InfrastructurePluginDeviceMetadata Metadata, RecordingStore Store)> WorldAsync()
    {
        var store = new RecordingStore();
        var services = new ServiceCollection();
        var databaseName = Guid.NewGuid().ToString();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddSingleton<ISystemClock>(new FixedClock());
        services.AddSingleton<IDeviceExposureMetadataStore>(store);
        var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(Me, "test.plugin", "Test Plugin", isEnabled: true, createdAtUtc: At));
            foreach (var id in new[] { OwnSensor, OtherClimate, OtherLock })
            {
                db.DeviceCloudExposures.Add(new DeviceCloudExposure(id, Other, JsonDocument.Parse("""{"zone":"x"}"""), At));
            }

            await db.SaveChangesAsync();
        }

        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("sensor-1", new OwnedDevice(Me, OwnSensor, "sensor"));
        owned.Own("climate-1", new OwnedDevice(Other, OtherClimate, "climate"));
        owned.Own("lock-1", new OwnedDevice(Other, OtherLock, "lock"));

        var metadata = new InfrastructurePluginDeviceMetadata(
            Me, PluginDeviceTypeScope.FromNames(["Climate"]), index,
            provider.GetRequiredService<IServiceScopeFactory>(), hostView: false);
        return (metadata, store);
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => At;
    }

    private sealed class RecordingStore : IDeviceExposureMetadataStore
    {
        public List<Guid> Written { get; } = [];

        public List<string?> WrittenJson { get; } = [];

        public List<Guid> Cleared { get; } = [];

        public Task<JsonDocument> SetKeyAsync(Guid logicalDeviceId, Guid owningPluginInstanceId, string key, string? valueJson, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ReplacePluginKeysAsync(Guid logicalDeviceId, Guid pluginInstanceId, string? pluginMetadataJson, DateTimeOffset now, CancellationToken ct)
        {
            Written.Add(logicalDeviceId);
            WrittenJson.Add(pluginMetadataJson);
            return Task.CompletedTask;
        }

        public Task<bool> ClearPluginKeysAsync(Guid logicalDeviceId, DateTimeOffset now, CancellationToken ct)
        {
            Cleared.Add(logicalDeviceId);
            return Task.FromResult(true);
        }
    }
}
