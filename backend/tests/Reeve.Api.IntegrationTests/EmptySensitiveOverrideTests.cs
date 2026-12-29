using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class EmptySensitiveOverrideTests
{
    private readonly ReeveApiFactory factory;

    public EmptySensitiveOverrideTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task WhitespaceOnlyOverride_ColumnIsNullAndSchemaSensitiveFieldIsEncrypted()
    {
        var adminId = await factory.CreateUserAsync("ws-only-override", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "WS_OVERRIDE_SMTP_PROBE_xkcd";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "whitespace-only override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.ws-test.example",
                ["SmtpPassword"] = smtpSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { " ", "\t", "  " });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        using var doc = JsonDocument.Parse(row.ValueJson);

        row.ValueJson.Should().NotContain(smtpSentinel,
            "symmetric pin: whitespace-only override normalises to null, schema fallback fires, " +
            "SmtpPassword must be encrypted at rest");
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "symmetric pin: schema-derived encryption must apply when the override is " +
            "whitespace-only (post-normalisation it is equivalent to a null override)");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "symmetric pin: whitespace-only entries normalise to null; the column must be NULL " +
            "so the read path falls back to the schema-derived sensitive set");

        var fetched = await service.GetInstanceAsync(adminId, created.Id, CancellationToken.None);
        fetched.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***",
            "symmetric pin: GET must mask the schema-declared sensitive field for a " +
            "whitespace-only override (read/write symmetry with the encryption path)");

        doc.RootElement.GetProperty("SmtpHost").GetString().Should().Be("smtp.ws-test.example");
    }

    [Fact]
    public async Task SingleEmptyStringOverride_ColumnIsNullAndSchemaSensitiveFieldIsEncrypted()
    {
        var adminId = await factory.CreateUserAsync("single-empty-str", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "SINGLE_EMPTY_SMTP_PROBE_zxcv";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "single empty-string override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.empty-str.example",
                ["SmtpPassword"] = smtpSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { "" });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        using var doc = JsonDocument.Parse(row.ValueJson);

        row.ValueJson.Should().NotContain(smtpSentinel,
            "symmetric pin: single empty-string override normalises to null; schema fallback " +
            "must encrypt SmtpPassword at rest");
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "symmetric pin: schema-derived encryption must apply when the override is a " +
            "single empty string (post-normalisation it is equivalent to a null override)");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "symmetric pin: new[]{\"\"} normalises to null and the column must remain NULL");

        var fetched = await service.GetInstanceAsync(adminId, created.Id, CancellationToken.None);
        fetched.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***",
            "symmetric pin: GET must mask the schema-declared sensitive field for a " +
            "single empty-string override (read/write symmetry)");
    }

    [Fact]
    public async Task MixedValidAndEmptyOverride_OnlyValidEntryRetained()
    {
        var adminId = await factory.CreateUserAsync("mixed-override", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "MIXED_SMTP_PROBE_qwer";
        const string fcmSentinel = "MIXED_FCM_PROBE_asdf";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "mixed valid+empty override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.mixed.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { "SmtpPassword", "", " " });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        using var doc = JsonDocument.Parse(row.ValueJson);

        row.ValueJson.Should().NotContain(smtpSentinel,
            "SmtpPassword is in the valid part of the mixed override → encrypted");
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "SmtpPassword survives from the mixed override → enc: prefix");

        row.ValueJson.Should().NotContain(fcmSentinel,
            "schema-sensitive FcmServiceAccountJson must be encrypted even when omitted from instance names");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:",
            "surviving instance names augment the schema-sensitive set");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().NotBeNull(
            "non-empty surviving override means the column IS written");
        var persisted = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persisted.Should().BeEquivalentTo(["SmtpPassword"],
            "only the valid entry survives; empty/whitespace entries are dropped");
    }

    [Fact]
    public async Task EmptyOverride_GetEndpoint_MasksBothSchemaSensitiveFields()
    {
        var adminId = await factory.CreateUserAsync("get-symmetry", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "GET_SMTP_PROBE_tyui";
        const string fcmSentinel = "GET_FCM_PROBE_ghij";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "GET symmetry",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.get-sym.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: Array.Empty<string>());

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");
        row.ValueJson.Should().NotContain(smtpSentinel,
            "SmtpPassword must be encrypted in the DB row");
        row.ValueJson.Should().NotContain(fcmSentinel,
            "FcmServiceAccountJson must be encrypted in the DB row");

        var fetched = await service.GetInstanceAsync(adminId, created.Id, CancellationToken.None);
        fetched.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***",
            "schema-declared sensitive field must be masked");
        fetched.Config.Should().ContainKey("FcmServiceAccountJson").WhoseValue.Should().Be("***",
            "schema-declared sensitive field must be masked");

        fetched.Config.Should().ContainKey("SmtpHost").WhoseValue.Should().Be("smtp.get-sym.example",
            "non-sensitive field must remain visible on GET");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "empty-override row must have NULL SensitiveFieldNamesJson");
    }

    [Fact]
    public async Task EmptyOverride_NoPlaintextInDb()
    {
        var adminId = await factory.CreateUserAsync("canary-empty-override", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "CANARY_SMTP_uuuu_PLAINTEXT_LEAK_CANARY";
        const string fcmSentinel = "CANARY_FCM_vvvv_PLAINTEXT_LEAK_CANARY";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "canary override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.canary.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: Array.Empty<string>());

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(smtpSentinel,
            "if SerializeSensitiveFieldNames returns '[]' for empty input " +
            "the write path uses an empty sensitive-set and this sentinel leaks to the DB as plaintext");
        row.ValueJson.Should().NotContain(fcmSentinel,
            "FcmServiceAccountJson must not appear as plaintext; " +
            "data at rest stays encrypted for an empty override");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "SmtpPassword must be ciphertext");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:",
            "FcmServiceAccountJson must be ciphertext");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "if the bug were present, '[]' would be stored here instead of NULL");
    }

    [Fact]
    public async Task FlatFormPluginWithWhitespaceOnlyOverride_DbRowContainsNoPlaintextSensitiveValue()
    {
        var adminId = await factory.CreateUserAsync("flat-ws-override", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "FLAT_WS_SMTP_yyy_PLAINTEXT_LEAK";
        const string fcmSentinel = "FLAT_WS_FCM_yyy_PLAINTEXT_LEAK";
        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "flat-form whitespace-only override",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.flat-ws.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { " ", "\t", "  " });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(smtpSentinel,
            "whitespace-only override must NOT cause SmtpPassword plaintext to land in the DB");
        row.ValueJson.Should().NotContain(fcmSentinel,
            "whitespace-only override must NOT cause FcmServiceAccountJson plaintext to land in the DB");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "a whitespace-only override must normalise to null and leave the column NULL");
    }
}
