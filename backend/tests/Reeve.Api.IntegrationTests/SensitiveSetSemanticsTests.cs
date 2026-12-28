using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class SensitiveSetSemanticsTests
{
    private readonly ReeveApiFactory factory;

    public SensitiveSetSemanticsTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task MultiStepUnion_persisted_set_is_intersection_with_FinalConfig()
    {
        var adminId = await factory.CreateUserAsync("probe-3", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "stub-config-flow",
            DisplayName: "multi-step union",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["fieldA_sentinel"] = "A_PLAINTEXT_LEAK",
                ["fieldB_sentinel"] = "B_PLAINTEXT_LEAK",
                ["fieldD_plain"] = "D_should_stay_plaintext",
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { "fieldA_sentinel", "fieldB_sentinel" });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings
            .AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain("A_PLAINTEXT_LEAK");
        row.ValueJson.Should().NotContain("B_PLAINTEXT_LEAK");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("fieldA_sentinel").GetString().Should().StartWith("enc:");
        doc.RootElement.GetProperty("fieldB_sentinel").GetString().Should().StartWith("enc:");
        doc.RootElement.GetProperty("fieldD_plain").GetString().Should().Be("D_should_stay_plaintext",
            "a field not in the sensitive override remains plaintext (this is the union/intersection edge case)");
        doc.RootElement.TryGetProperty("fieldC_sentinel", out _).Should().BeFalse(
            "fields the plugin chose not to put in FinalConfig must not appear in the DB row");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        var persisted = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persisted.Should().BeEquivalentTo(["fieldA_sentinel", "fieldB_sentinel"]);
    }

    [Fact]
    public async Task CaseInsensitiveDedup_persisted_set_has_one_entry()
    {
        var adminId = await factory.CreateUserAsync("probe-4", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "stub-config-flow",
            DisplayName: "case dedup",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["apiToken"] = "TOKEN_VALUE_aaa",
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { "apiToken", "APITOKEN", "ApiToken" });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().NotBeNullOrEmpty();

        var persisted = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persisted.Should().HaveCount(1,
            "SerializeSensitiveFieldNames must collapse case-variant duplicates");

        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");
        row.ValueJson.Should().NotContain("TOKEN_VALUE_aaa",
            "case-insensitive matching between persisted set and config keys must still encrypt the value");
    }

    [Fact]
    public async Task NullOverride_falls_back_to_schema()
    {
        var adminId = await factory.CreateUserAsync("probe-7-null", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string sentinel = "NULL_SMTP_PROBE_xyz";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "null override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.example.com",
                ["SmtpPassword"] = sentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: null);

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");
        row.ValueJson.Should().NotContain(sentinel,
            "null override must fall back to the schema-declared sensitive set");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "null override means the per-instance JSON is never written");
    }

    [Fact]
    public async Task EmptyOverride_is_equivalent_to_null_and_falls_back_to_schema()
    {
        var adminId = await factory.CreateUserAsync("probe-7-empty", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string sentinel = "EMPTY_PROBE_ppp";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "empty override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.example.com",
                ["SmtpPassword"] = sentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: Array.Empty<string>());

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(sentinel,
            "empty override must fall back to the schema-declared sensitive set (encryption applied)");
        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "SmtpPassword is sensitive in the schema; the schema fallback must encrypt it");
        doc.RootElement.GetProperty("SmtpHost").GetString().Should().Be("smtp.example.com",
            "non-sensitive fields remain plaintext");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "an empty override must leave SensitiveFieldNamesJson NULL (symmetric with null override)");

        var resp = await service.GetInstanceAsync(adminId, created.Id, CancellationToken.None);
        resp.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***",
            "GET continues to mask SmtpPassword; now backed by ciphertext on disk, not plaintext");
        resp.Config.Should().ContainKey("SmtpHost").WhoseValue.Should().Be("smtp.example.com");
    }

    [Fact]
    public async Task FlatFormPluginWithEmptyOverride_DbRowContainsNoPlaintextSensitiveValue()
    {
        var adminId = await factory.CreateUserAsync("flat-empty-override", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "FLAT_EMPTY_SMTP_zzz_PLAINTEXT_LEAK";
        const string fcmSentinel = "FLAT_EMPTY_FCM_zzz_PLAINTEXT_LEAK";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "flat-form empty override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.flat-empty.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: Array.Empty<string>());

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(smtpSentinel,
            "empty override must NOT cause SmtpPassword plaintext to land in the DB");
        row.ValueJson.Should().NotContain(fcmSentinel,
            "empty override must NOT cause FcmServiceAccountJson plaintext to land in the DB");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "an empty override must not write a stale empty-array sentinel into the row");
    }

    [Fact]
    public async Task EmptyConfig_does_not_throw_and_returns_empty_config()
    {
        var adminId = await factory.CreateUserAsync("probe-8", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "stub-config-flow",
            DisplayName: "empty FinalConfig",
            IsEnabled: false,
            Config: new Dictionary<string, string>());

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: Array.Empty<string>());

        created.Config.Should().BeEmpty();

        var fetched = await service.GetInstanceAsync(adminId, created.Id, CancellationToken.None);
        fetched.Config.Should().BeEmpty();
    }

    [Fact]
    public async Task NullSensitiveFieldNamesJson_falls_back_to_schema()
    {
        var adminId = await factory.CreateUserAsync("probe-9", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var settingsStore = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();

        var now = clock.UtcNow;
        var instanceId = Guid.NewGuid();

        var flatInstance = new PluginInstance(instanceId, "notifications", "Flat Instance", false, now);
        dbContext.PluginInstances.Add(flatInstance);
        dbContext.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), instanceId,
            IntegrationHealthStatus.Unknown, null, "Seeded directly in the database."));
        await dbContext.SaveChangesAsync();

        const string sentinel = "SEEDED_SMTP_PROBE_qqq";
        await settingsStore.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.flat.example",
                ["SmtpPassword"] = sentinel,
            },
            sensitiveFieldNames: new[] { "SmtpPassword" },
            now);

        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == instanceId.ToString("N") && s.SettingKey == "settings");
        row.ValueJson.Should().NotContain(sentinel);

        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
        var fetched = await service.GetInstanceAsync(adminId, instanceId, CancellationToken.None);
        fetched.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***",
            "a row with NULL SensitiveFieldNamesJson must still mask via the factory schema");
        fetched.Config.Should().ContainKey("SmtpHost").WhoseValue.Should().Be("smtp.flat.example");
    }

    [Fact]
    public async Task PreExistingFlatFormRow_update_still_uses_schema()
    {
        var adminId = await factory.CreateUserAsync("probe-10", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var settingsStore = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
        var now = clock.UtcNow;

        var instanceId = Guid.NewGuid();
        var flatInstance = new PluginInstance(instanceId, "notifications", "Flat Instance", false, now);
        dbContext.PluginInstances.Add(flatInstance);
        dbContext.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), instanceId,
            IntegrationHealthStatus.Unknown, null, "Seeded directly in the database."));
        await dbContext.SaveChangesAsync();

        await settingsStore.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["SmtpHost"] = "smtp.original", ["SmtpPassword"] = "INITIAL_PROBE" },
            sensitiveFieldNames: new[] { "SmtpPassword" },
            now);

        const string newSentinel = "UPDATED_PROBE_rrr";
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
        await service.UpdateInstanceAsync(adminId, instanceId,
            new UpdatePluginInstanceRequest(
                DisplayName: "Flat Instance",
                IsEnabled: false,
                Config: new Dictionary<string, string>
                {
                    ["SmtpHost"] = "smtp.updated",
                    ["SmtpPassword"] = newSentinel,
                }),
            CancellationToken.None);

        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == instanceId.ToString("N") && s.SettingKey == "settings");
        row.ValueJson.Should().NotContain(newSentinel,
            "a NULL-JSON row must continue to honour the factory schema on UPDATE");
        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:");
        doc.RootElement.GetProperty("SmtpHost").GetString().Should().Be("smtp.updated");

        var updatedInstance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId);
        updatedInstance.SensitiveFieldNamesJson.Should().BeNull(
            "UpdateInstanceAsync must not backfill the JSON column for capability rows");
    }
}
