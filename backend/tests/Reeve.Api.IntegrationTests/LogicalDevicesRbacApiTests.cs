using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class LogicalDevicesRbacApiTests(ReeveApiFactory factory) : IDisposable
{
    private readonly HttpClient client = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task Rename_unauthorized_user_returns_403()
    {
        await factory.ResetDatabaseAsync();
        var userId = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(userId, "no-perms");
        TestAuthHandler.UserId = userId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");
        var deviceId = await factory.CreateLogicalDeviceAsync("Light", "Old Name", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{deviceId}/name", new RenameLogicalDeviceRequest("New Name"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Remove_unauthorized_user_returns_403_and_keeps_device()
    {
        await factory.ResetDatabaseAsync();
        var userId = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(userId, "no-perms-remove");
        TestAuthHandler.UserId = userId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");
        var deviceId = await factory.CreateLogicalDeviceAsync("Light", "Keep Me", null, pluginId, "ext-1");

        var response = await client.DeleteAsync($"api/logical-devices/{deviceId}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await dbContext.LogicalDevices.AnyAsync(d => d.Id == deviceId)).Should().BeTrue();
    }

    [Fact]
    public async Task GetById_user_with_HiddenOverride_returns_404()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var userId = TestAuthHandler.UserId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");
        var deviceId = await factory.CreateLogicalDeviceAsync("Light", "Hidden Device", null, pluginId, "ext-1");

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var response = await client.GetAsync($"api/logical-devices/{deviceId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Merge_user_without_control_on_source_returns_403()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var userId = TestAuthHandler.UserId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "ext-1");
        var sourceId = await factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "ext-2");

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, sourceId, DeviceAccessOverrideMode.ViewOnly, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var response = await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceId}", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task List_only_returns_visible_devices_for_user()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var userId = TestAuthHandler.UserId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");
        var visibleId = await factory.CreateLogicalDeviceAsync("Light", "Visible", null, pluginId, "ext-1");
        var hiddenId = await factory.CreateLogicalDeviceAsync("Light", "Hidden", null, pluginId, "ext-2");

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, hiddenId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var response = await client.GetAsync("api/logical-devices");

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();
        result!.Items.Should().ContainSingle(i => i.Id == visibleId);
        result.Items.Should().NotContain(i => i.Id == hiddenId);
    }

    [Fact]
    public async Task List_with_pagination_and_RBAC_returns_correct_totalCount()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var userId = TestAuthHandler.UserId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");

        var v1 = await factory.CreateLogicalDeviceAsync("Light", "Visible 1", null, pluginId, "ext-1");
        var v2 = await factory.CreateLogicalDeviceAsync("Light", "Visible 2", null, pluginId, "ext-2");
        var v3 = await factory.CreateLogicalDeviceAsync("Light", "Visible 3", null, pluginId, "ext-3");
        var h1 = await factory.CreateLogicalDeviceAsync("Light", "Hidden 1", null, pluginId, "ext-4");
        var h2 = await factory.CreateLogicalDeviceAsync("Light", "Hidden 2", null, pluginId, "ext-5");

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, h1, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, h2, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var response = await client.GetAsync("api/logical-devices?pageSize=2&pageIndex=0");

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();

        result!.TotalCount.Should().Be(3);
        result.Items.Should().HaveCount(2);

        var response2 = await client.GetAsync("api/logical-devices?pageSize=2&pageIndex=1");
        var result2 = await response2.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();

        result2!.TotalCount.Should().Be(3);
        result2.Items.Should().HaveCount(1);
    }

    [Fact]
    public async Task List_user_without_base_permission_sees_only_explicit_ViewOnly_overrides()
    {
        await factory.ResetDatabaseAsync();
        var userId = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(userId, "low-priv");
        TestAuthHandler.UserId = userId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");
        var visibleId = await factory.CreateLogicalDeviceAsync("Light", "Explicitly Allowed", null, pluginId, "ext-1");
        var hiddenId = await factory.CreateLogicalDeviceAsync("Light", "Not Allowed", null, pluginId, "ext-2");

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, visibleId, DeviceAccessOverrideMode.ViewOnly, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var response = await client.GetAsync("api/logical-devices");

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();
        result!.TotalCount.Should().Be(1);
        result.Items.Should().ContainSingle(i => i.Id == visibleId);
    }

    [Fact]
    public async Task List_respects_TimeWindow_restrictions()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var userId = TestAuthHandler.UserId;

        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test");
        var restrictedId = await factory.CreateLogicalDeviceAsync("Light", "Time Restricted", null, pluginId, "ext-1");
        var alwaysVisibleId = await factory.CreateLogicalDeviceAsync("Light", "Always Visible", null, pluginId, "ext-2");

        factory.Clock.UtcNow = new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero);

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
                Guid.NewGuid(),
                userId,
                restrictedId,
                DayOfWeek.Tuesday,
                new TimeOnly(0, 0),
                new TimeOnly(23, 59, 59)));
            await dbContext.SaveChangesAsync();
        }

        var response = await client.GetAsync("api/logical-devices");

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();

        result!.TotalCount.Should().Be(1);
        result.Items.Should().ContainSingle(i => i.Id == alwaysVisibleId);
        result.Items.Should().NotContain(i => i.Id == restrictedId);

        factory.Clock.UtcNow = new DateTimeOffset(2026, 4, 28, 10, 0, 0, TimeSpan.Zero);

        var response2 = await client.GetAsync("api/logical-devices");
        var result2 = await response2.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();

        result2!.TotalCount.Should().Be(2);
        result2.Items.Should().Contain(i => i.Id == restrictedId);
    }
}
