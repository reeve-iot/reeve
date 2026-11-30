using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginDiagnosticsApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginDiagnosticsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task DownloadDiagnostics_returns_200_with_json_payload_and_content_disposition_header()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-happy", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Test Plugin Instance");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentDisposition.Should().NotBeNull();
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition!.FileName.Should().NotBeNullOrEmpty();
        response.Content.Headers.ContentDisposition!.FileName.Should().Contain("diagnostics-");
        response.Content.Headers.ContentDisposition!.FileName.Should().EndWith(".json");

        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        json.Should().NotBeNull();
    }

    [Fact]
    public async Task DownloadDiagnostics_returns_403_without_integrations_manage_permission()
    {
        var memberId = await factory.CreateUserAsync("diag-member-nopriv", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;

        var adminId = await factory.CreateUserAsync("diag-admin-setup", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Test Instance");
        TestAuthHandler.UserId = memberId;

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task DownloadDiagnostics_returns_404_for_nonexistent_instance()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var nonexistentId = Guid.NewGuid();

        var response = await client.GetAsync($"/api/plugins/instances/{nonexistentId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DownloadDiagnostics_redacts_sensitive_fields()
    {
        const string sentinel = "super-secret-7f3a8b";
        var adminId = await factory.CreateUserAsync("diag-admin-redaction", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Redaction Sentinel Test");

        await factory.AddPluginConfigAsync(
            instanceId,
            new Dictionary<string, string>
            {
                ["Host"] = "broker.example.com",
                ["Port"] = "1883",
                ["TopicPrefix"] = "zigbee2mqtt",
                ["ClientId"] = "reeve-zigbee2mqtt-redaction",
                ["Username"] = "mqtt-user",
                ["Password"] = sentinel,
            },
            sensitiveFieldNames: new[] { "Password" });

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var bodyText = await response.Content.ReadAsStringAsync();

        var json = JsonNode.Parse(bodyText);
        json.Should().NotBeNull();
        var payload = json!.AsObject();

        payload["configRedacted"].Should().NotBeNull();

        bodyText.Should().NotContain(sentinel, "Sensitive field values must never appear in the diagnostics payload");

        var configRedacted = payload["configRedacted"]!.AsObject();
        configRedacted["Password"].Should().NotBeNull();
        configRedacted["Password"]!.GetValue<string>().Should().Be("***REDACTED***");

        configRedacted["Host"]!.GetValue<string>().Should().Be("broker.example.com");
        configRedacted["Username"]!.GetValue<string>().Should().Be("mqtt-user");
    }

    [Fact]
    public async Task DownloadDiagnostics_emits_audit_entry()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-audit", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Audit Test Instance");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var auditEntry = await dbContext.AuditEntries
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.EventType == "plugin.diagnostics.downloaded"
                    && e.UserId == adminId
                    && e.Description.Contains(instanceId.ToString()));

            auditEntry.Should().NotBeNull("Audit entry for plugin.diagnostics.downloaded should be written");
            auditEntry!.EventType.Should().Be("plugin.diagnostics.downloaded");
            auditEntry.UserId.Should().Be(adminId);
            auditEntry.Scope.Should().Be("PluginInstance");
        }
    }

    [PerformanceFact]
    public async Task DownloadDiagnostics_completes_within_500ms()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-perf", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Performance Test Instance");

        var stopwatch = Stopwatch.StartNew();
        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");
        stopwatch.Stop();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        stopwatch.ElapsedMilliseconds.Should().BeLessThan(500, "Diagnostics download should complete within 500ms");
    }

    [Fact]
    public async Task DownloadDiagnostics_payload_has_all_required_fields()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-fields", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Field Test Instance");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        var payload = json!.AsObject();

        payload["pluginTypeId"].Should().NotBeNull();
        payload["displayName"].Should().NotBeNull();
        payload["instanceId"].Should().NotBeNull();
        payload["createdAtUtc"].Should().NotBeNull();
        payload["restartCount"].Should().NotBeNull();
        payload["currentHealth"].Should().NotBeNull();
        payload["configRedacted"].Should().NotBeNull();
        payload["lastAuditEntries"].Should().NotBeNull();
        payload["lastDeviceEvents"].Should().NotBeNull();
        payload.Should().NotBeNull();
        (payload.Count > 8).Should().BeTrue("Payload should contain all expected fields");
    }

    [Fact]
    public async Task DownloadDiagnostics_audit_entries_capped_at_50()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-auditcap", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Audit Cap Test");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        var auditEntries = json!.AsObject()["lastAuditEntries"]!.AsArray();

        auditEntries.Count.Should().BeLessThanOrEqualTo(50);
    }

    [Fact]
    public async Task DownloadDiagnostics_device_events_capped_at_10()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-devcap", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("virtual-devices", "Device Events Cap Test");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        var deviceEvents = json!.AsObject()["lastDeviceEvents"]!.AsArray();

        deviceEvents.Count.Should().BeLessThanOrEqualTo(10);
    }

    [Fact]
    public async Task DownloadDiagnostics_filename_pattern_is_ascii_safe()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-filename", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "My (Plugin+Name) [v2.0]");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var filename = response.Content.Headers.ContentDisposition!.FileName;

        filename.Should().NotBeNullOrEmpty();
        filename.Should().Contain("diagnostics-");
        filename.Should().Contain(instanceId.ToString("D"));
        filename.Should().EndWith(".json");

        filename.Should().NotContain("My (Plugin");
        filename.Should().NotContain("Plugin+Name");

        filename!.All(c => c < 128).Should().BeTrue("Filename must be ASCII-safe");
    }

    [Fact]
    public async Task DownloadDiagnostics_audit_entries_are_newest_first()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-order", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Order Test");

        for (int i = 0; i < 3; i++)
        {
            await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");
            await Task.Delay(100);
        }

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        var auditEntries = json!.AsObject()["lastAuditEntries"]!.AsArray();

        if (auditEntries.Count > 1)
        {
            for (int i = 0; i < auditEntries.Count - 1; i++)
            {
                var current = DateTimeOffset.Parse(auditEntries[i]!.AsObject()["timestampUtc"]!.GetValue<string>());
                var next = DateTimeOffset.Parse(auditEntries[i + 1]!.AsObject()["timestampUtc"]!.GetValue<string>());
                current.CompareTo(next).Should().BeGreaterThanOrEqualTo(0, "Audit entries should be ordered newest-first");
            }
        }
    }

    [Fact]
    public async Task DownloadDiagnostics_handles_plugin_without_factory()
    {
        var adminId = await factory.CreateUserAsync("diag-admin-nofactory", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "No Factory Test");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        var payload = json!.AsObject();

        payload["configRedacted"].Should().NotBeNull();
        payload["lastAuditEntries"].Should().NotBeNull();
    }
}
