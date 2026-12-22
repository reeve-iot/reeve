using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class PluginReloadUxTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginReloadUxTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task GetInstance_includes_sha_fields_in_response()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-sha-fields", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "SHA Fields Test");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var instance = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        instance.Should().NotBeNull();
        instance!.Id.Should().Be(instanceId);

        instance.UpdateAvailable.Should().BeFalse(
            "updateAvailable must be false when no pending SHA is stored");
        instance.PendingAssemblySha256.Should().BeNull(
            "nothing newer than the running build is installed");
    }

    [Fact]
    public async Task Reload_emits_plugin_reload_requested_and_completed_audit_events()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-audit-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Audit Reload Test", isEnabled: false);

        var enableResponse = await client.PutAsJsonAsync(
            $"/api/plugins/instances/{instanceId}/enabled",
            new SetPluginInstanceEnabledRequest(true));
        enableResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        await factory.RunPluginInstanceAsync(instanceId);

        var reloadResponse = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);
        reloadResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var requestedEntry = await db.AuditEntries
            .Where(a => a.EventType == "plugin.reload.requested")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();

        requestedEntry.Should().NotBeNull(
            "plugin.reload.requested audit entry must be emitted when reload is triggered");

        requestedEntry!.MetadataJson.Should().NotBeNullOrEmpty(
            "plugin.reload.requested must carry metadata");

        var requestedMetadata = JsonDocument.Parse(requestedEntry.MetadataJson!);
        requestedMetadata.RootElement.TryGetProperty("instanceId", out var instanceIdProp).Should().BeTrue(
            "plugin.reload.requested metadata must include instanceId");
        instanceIdProp.GetGuid().Should().Be(instanceId,
            "plugin.reload.requested metadata instanceId must match the reloaded instance");

        requestedMetadata.RootElement.TryGetProperty("fromSha", out _).Should().BeTrue(
            "plugin.reload.requested must include fromSha field");
        requestedMetadata.RootElement.TryGetProperty("toSha", out _).Should().BeTrue(
            "plugin.reload.requested must include toSha field");

        var completedEntry = await db.AuditEntries
            .Where(a => a.EventType == "plugin.reload.completed")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();

        completedEntry.Should().NotBeNull(
            "plugin.reload.completed audit entry must be emitted after a successful reload");

        var completedMetadata = JsonDocument.Parse(completedEntry!.MetadataJson!);
        completedMetadata.RootElement.TryGetProperty("instanceId", out var completedInstanceIdProp).Should().BeTrue(
            "plugin.reload.completed metadata must include instanceId");
        completedInstanceIdProp.GetGuid().Should().Be(instanceId);

        completedMetadata.RootElement.TryGetProperty("durationMs", out _).Should().BeTrue(
            "plugin.reload.completed metadata must include durationMs");
        completedMetadata.RootElement.TryGetProperty("newSha", out _).Should().BeTrue(
            "plugin.reload.completed metadata must include newSha");
    }

    [Fact]
    public async Task Reload_emits_plugin_reload_failed_audit_event_when_plugin_is_not_running()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-audit-fail", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Audit Reload Fail Test", isEnabled: false);

        var reloadResponse = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);
        reloadResponse.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "reload of a disabled plugin must return 409");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var failedEntry = await db.AuditEntries
            .Where(a => a.EventType == "plugin.reload.failed")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();

        failedEntry.Should().NotBeNull(
            "plugin.reload.failed audit entry must be emitted when a reload attempt fails");

        failedEntry!.MetadataJson.Should().NotBeNullOrEmpty();
        var failedMetadata = JsonDocument.Parse(failedEntry.MetadataJson!);
        failedMetadata.RootElement.TryGetProperty("instanceId", out var failedInstanceIdProp).Should().BeTrue(
            "plugin.reload.failed metadata must include instanceId");
        failedInstanceIdProp.GetGuid().Should().Be(instanceId);

        failedMetadata.RootElement.TryGetProperty("reason", out var reasonProp).Should().BeTrue(
            "plugin.reload.failed metadata must include a reason");
        reasonProp.GetString().Should().NotBeNullOrEmpty(
            "reason must be a non-empty string explaining why the reload failed");
    }

    [Fact]
    public async Task GetReloadPreview_returns_preview_with_empty_affected_devices_when_no_devices()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-preview-empty", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Preview Empty Devices");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/reload-preview");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await response.Content.ReadFromJsonAsync<PluginReloadPreviewResponse>();
        preview.Should().NotBeNull();
        preview!.AffectedDevices.Should().BeEmpty(
            "no logical devices are associated with this instance, so affectedDevices must be empty");
    }

    [Fact]
    public async Task GetReloadPreview_includes_affected_devices_derived_server_side()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-preview-devices", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Preview With Devices");
        var device1Id = await factory.CreateDeviceWithPluginInstanceAsync("0xdev001", "Living Room Light", instanceId);
        var device2Id = await factory.CreateDeviceWithPluginInstanceAsync("0xdev002", "Kitchen Sensor", instanceId);

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/reload-preview");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await response.Content.ReadFromJsonAsync<PluginReloadPreviewResponse>();
        preview.Should().NotBeNull();
        preview!.AffectedDevices.Should().HaveCount(2,
            "affectedDevices must include all logical devices backed by this plugin instance");
        preview.AffectedDevices.Select(d => d.Id).Should().Contain(device1Id,
            "Living Room Light must be in the affected devices list");
        preview.AffectedDevices.Select(d => d.Id).Should().Contain(device2Id,
            "Kitchen Sensor must be in the affected devices list");
    }

    [Fact]
    public async Task GetReloadPreview_returns_404_for_nonexistent_instance()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-preview-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync($"/api/plugins/instances/{Guid.NewGuid()}/reload-preview");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetReloadPreview_returns_403_for_member_user()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-preview-setup-403", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Preview 403 Test");

        var memberId = await factory.CreateUserAsync("reload-ux-preview-member-403", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/reload-preview");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetReloadPreview_shows_null_sha_fields_for_test_env_plugin()
    {
        var adminId = await factory.CreateUserAsync("reload-ux-preview-null-sha", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Preview Null SHA");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/reload-preview");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await response.Content.ReadFromJsonAsync<PluginReloadPreviewResponse>();
        preview.Should().NotBeNull();
        preview!.LoadedSha.Should().BeNull(
            "loadedSha is null when no DLL assembly path is tracked for this plugin in test env");
        preview.PendingSha.Should().BeNull(
            "pendingSha is null when no pending change is recorded for this plugin in test env");
        preview.FromVersion.Should().BeNull("fromVersion is null until manifest integration");
        preview.ToVersion.Should().BeNull("toVersion is null until manifest integration");
    }
}
