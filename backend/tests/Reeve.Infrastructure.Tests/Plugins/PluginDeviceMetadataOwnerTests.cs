using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDeviceMetadataOwnerTests
{
    private sealed record World(InfrastructurePluginDeviceMetadata Metadata, IDeviceExposureMetadataStore Store, Guid InstanceId, Guid DeviceId, ServiceProvider Provider);

    private static async Task<World> WorldAsync(bool instanceRowExists, Guid? ownerOverride = null)
    {
        var instanceId = Guid.NewGuid();
        var store = Substitute.For<IDeviceExposureMetadataStore>();
        var services = new ServiceCollection();
        var databaseName = Guid.NewGuid().ToString();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddSingleton(Substitute.For<ISystemClock>());
        services.AddSingleton(store);
        var provider = services.BuildServiceProvider();
        if (instanceRowExists)
        {
            using var seed = provider.CreateScope();
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(instanceId, "test.plugin", "Test Plugin", isEnabled: true, createdAtUtc: DateTimeOffset.UnixEpoch));
            await db.SaveChangesAsync();
        }

        var deviceId = Guid.NewGuid();
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("sensor-1", new OwnedDevice(ownerOverride ?? instanceId, deviceId, "sensor"));
        var metadata = new InfrastructurePluginDeviceMetadata(
            instanceId, PluginDeviceTypeScope.AllTypes, index, provider.GetRequiredService<IServiceScopeFactory>(), hostView: false);
        return new World(metadata, store, instanceId, deviceId, provider);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_is_stored_for_a_plugin_instance_and_refused_for_a_lane_without_one(bool instanceRowExists)
    {
        var w = await WorldAsync(instanceRowExists);
        await using var _ = w.Provider;
        using var doc = JsonDocument.Parse("{\"note\":1}");
        var write = () => w.Metadata.SetAsync(w.DeviceId, doc, CancellationToken.None);

        if (instanceRowExists)
            await write.Should().NotThrowAsync();
        else
            await write.Should().ThrowAsync<InvalidOperationException>();
        await w.Store.Received(instanceRowExists ? 1 : 0).ReplacePluginKeysAsync(
            Arg.Any<Guid>(), w.InstanceId, Arg.Any<string?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_clear_runs_for_the_calling_plugin_instance_and_is_refused_for_a_lane_without_one(bool instanceRowExists)
    {
        var w = await WorldAsync(instanceRowExists);
        await using var _ = w.Provider;
        var clear = () => w.Metadata.DeleteAsync(w.DeviceId, CancellationToken.None);

        if (instanceRowExists)
            await clear.Should().NotThrowAsync();
        else
            await clear.Should().ThrowAsync<InvalidOperationException>();
        await w.Store.Received(instanceRowExists ? 1 : 0).ClearPluginKeysAsync(
            w.DeviceId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_write_or_clear_on_a_device_another_plugin_instance_owns_is_refused_and_stores_nothing()
    {
        var w = await WorldAsync(instanceRowExists: true, ownerOverride: Guid.NewGuid());
        await using var _ = w.Provider;
        using var doc = JsonDocument.Parse("{\"note\":1}");

        await w.Metadata.Invoking(m => m.SetAsync(w.DeviceId, doc, CancellationToken.None)).Should().ThrowAsync<PluginPermissionDeniedException>();
        await w.Metadata.Invoking(m => m.DeleteAsync(w.DeviceId, CancellationToken.None)).Should().ThrowAsync<PluginPermissionDeniedException>();
        await w.Store.DidNotReceiveWithAnyArgs().ReplacePluginKeysAsync(default, default, default, default, default);
        await w.Store.DidNotReceiveWithAnyArgs().ClearPluginKeysAsync(default, default, default);
    }
}
