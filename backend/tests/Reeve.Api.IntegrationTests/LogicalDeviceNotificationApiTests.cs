using System.Net.Http.Json;
using AwesomeAssertions;
using NSubstitute;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Requests;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class LogicalDeviceNotificationApiTests : IAsyncLifetime, IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public LogicalDeviceNotificationApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        _factory.Clock.Reset();
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        await _factory.GrantDevicesManageAsync();
        _factory.Notifier.ClearReceivedCalls();
    }

    // xUnit v3 calls only DisposeAsync when a class has both, so the reset in Dispose runs from here.
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Rename_calls_notifier_with_changed_event()
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("zigbee2mqtt", "Z2M");
        var logicalDeviceId = await _factory.CreateLogicalDeviceAsync("Light", "Old Name", null, pluginId, "0x123");
        var client = _factory.CreateClient();

        var response = await client.PutAsJsonAsync($"/api/logical-devices/{logicalDeviceId}/name", new RenameLogicalDeviceRequest("New Name"));

        response.EnsureSuccessStatusCode();
        await _factory.Notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == logicalDeviceId && e.Snapshot.FriendlyName == "New Name"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Merge_calls_notifier_with_changed_target_then_removed_source()
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("zigbee2mqtt", "Z2M");
        var targetId = await _factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "0x1");
        var sourceId = await _factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "0x2");
        var client = _factory.CreateClient();

        var response = await client.PostAsync($"/api/logical-devices/{targetId}/merge/{sourceId}", null);

        response.EnsureSuccessStatusCode();

        Received.InOrder(async () =>
        {
            await _factory.Notifier.NotifyLogicalDeviceChangedAsync(
                Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == targetId && e.Snapshot.Sources.Count == 2),
                Arg.Any<CancellationToken>());
            await _factory.Notifier.NotifyLogicalDeviceRemovedAsync(
                Arg.Is<LogicalDeviceRemovedEvent>(e => e.LogicalDeviceId == sourceId),
                Arg.Any<DeviceViewers?>(),
                Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task DetachSource_calls_notifier_for_origin_and_new_device()
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("zigbee2mqtt", "Z2M");

        Guid logicalDeviceId;
        Guid source1Id;
        Guid source2Id;
        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
            var now = DateTimeOffset.UtcNow;
            var s1 = new Reeve.Domain.Entities.DeviceSource(pluginId, "0x1", "Light", "1.0", now);
            var s2 = new Reeve.Domain.Entities.DeviceSource(pluginId, "0x2", "Light", "1.0", now);
            var ld = new Reeve.Domain.Entities.LogicalDevice(Guid.NewGuid(), "Light", "Composite", null, s1, now);
            ld.AttachSource(s2, now);
            dbContext.LogicalDevices.Add(ld);
            await dbContext.SaveChangesAsync();
            logicalDeviceId = ld.Id;
            source1Id = s1.Id;
            source2Id = s2.Id;
        }

        var client = _factory.CreateClient();

        var response = await client.PostAsync($"/api/logical-devices/{logicalDeviceId}/sources/{source2Id}/detach", null);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<DetachedLogicalDeviceDto>();
        result.Should().NotBeNull();
        var newLogicalDeviceId = result!.NewLogicalDeviceId;

        await _factory.Notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == logicalDeviceId),
            Arg.Any<CancellationToken>());
        await _factory.Notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e => e.LogicalDeviceId == newLogicalDeviceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AssignRoom_failure_does_not_call_notifier()
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("zigbee2mqtt", "Z2M");
        var logicalDeviceId = await _factory.CreateLogicalDeviceAsync("Light", "Test", null, pluginId, "0x123");
        var client = _factory.CreateClient();
        var nonExistentRoomId = Guid.NewGuid();

        var response = await client.PutAsJsonAsync($"/api/logical-devices/{logicalDeviceId}/room", new AssignRoomRequest(nonExistentRoomId));

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        await _factory.Notifier.DidNotReceiveWithAnyArgs().NotifyLogicalDeviceChangedAsync(default!, default);
    }
}
