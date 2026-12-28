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
public sealed class SensitiveOverrideNormalisationTests
{
    private readonly ReeveApiFactory factory;

    public SensitiveOverrideNormalisationTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task MixedInput_FilterAndKeep_EncSetContainsOnlyValidEntries()
    {
        var adminId = await factory.CreateUserAsync("mixed-input", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "MIXED_SMTP_aaaa_PROBE";
        const string fcmSentinel = "MIXED_FCM_aaaa_PROBE";

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "mixed input",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.mixed.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { "SmtpPassword", " ", "", "FcmServiceAccountJson" });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(smtpSentinel,
            "SmtpPassword is in the surviving part of the mixed override and must be encrypted");
        row.ValueJson.Should().NotContain(fcmSentinel,
            "FcmServiceAccountJson is in the surviving part of the mixed override and must be encrypted");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "filter-and-keep — SmtpPassword survives normalisation and is encrypted");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:",
            "filter-and-keep — FcmServiceAccountJson survives normalisation and is encrypted");

        doc.RootElement.GetProperty("SmtpHost").GetString().Should().Be("smtp.mixed.example",
            "non-sensitive field must stay plaintext when the valid override entries don't include it");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().NotBeNull(
            "at least one valid entry survived normalisation so the column must be written");
        var persisted = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persisted.Should().BeEquivalentTo(["SmtpPassword", "FcmServiceAccountJson"],
            "column must contain exactly the valid survivors; whitespace/empty entries are dropped");
    }

    [Fact]
    public async Task TrimSurvivors_PaddedFieldName_IsNormalisedAndEncrypted()
    {
        var adminId = await factory.CreateUserAsync("trim-survivors", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "TRIM_SMTP_bbbb_PROBE";
        const string fcmSentinel = "TRIM_FCM_bbbb_PROBE";

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "trim survivors",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.trim.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { "  SmtpPassword  " });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        using var doc = JsonDocument.Parse(row.ValueJson);

        row.ValueJson.Should().NotContain(smtpSentinel,
            "trim happens before the empty-check; trimmed 'SmtpPassword' must match the config key");
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "'  SmtpPassword  ' trims to 'SmtpPassword' → encryption applied");

        row.ValueJson.Should().NotContain(fcmSentinel,
            "schema-sensitive FcmServiceAccountJson must be encrypted even though instance names omit it");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:",
            "the schema-sensitive FcmServiceAccountJson stays encrypted even though the instance names omit it");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().NotBeNull(
            "one valid survivor means the column is written");
        var persisted = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persisted.Should().ContainSingle().And.Contain("SmtpPassword",
            "the stored name must be the trimmed form; no leading/trailing spaces");
    }

    [Fact]
    public async Task NullEntriesFilteredViaRuntimeCast_ValidEntryRetained()
    {
        var adminId = await factory.CreateUserAsync("null-entries", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "NULL_ENTRY_SMTP_cccc_PROBE";

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "null-entry filtering",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.null-entry.example",
                ["SmtpPassword"] = smtpSentinel,
            });

        var withNullEntries = (IReadOnlyCollection<string>)(object)new string?[] { null!, "SmtpPassword", null! };

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: withNullEntries);

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        using var doc = JsonDocument.Parse(row.ValueJson);

        row.ValueJson.Should().NotContain(smtpSentinel,
            "null entries are dropped by IsNullOrWhiteSpace; 'SmtpPassword' survives and is encrypted");
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "only 'SmtpPassword' survives from [null, 'SmtpPassword', null]");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().NotBeNull();
        var persisted = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persisted.Should().ContainSingle().And.Contain("SmtpPassword",
            "null entries removed; valid entry persisted");
    }

    [Fact]
    public async Task AllWhitespaceTabsNewlines_NormalisesToNull_SchemaFallback()
    {
        var adminId = await factory.CreateUserAsync("all-ws-variants", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "ALL_WS_SMTP_dddd_PROBE";
        const string fcmSentinel = "ALL_WS_FCM_dddd_PROBE";

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "all-whitespace variants",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.all-ws.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { " ", "\t", "\n", "  \t  " });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(smtpSentinel,
            "all-whitespace override (including tabs/newlines) normalises to null; schema encrypts SmtpPassword");
        row.ValueJson.Should().NotContain(fcmSentinel,
            "all-whitespace override normalises to null; schema encrypts FcmServiceAccountJson");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "schema fallback applied — SmtpPassword must carry enc: prefix");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:",
            "schema fallback applied — FcmServiceAccountJson must carry enc: prefix");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "all-whitespace override normalises to null; column must be NULL (schema fallback path)");

        var fetched = await service.GetInstanceAsync(adminId, created.Id, CancellationToken.None);
        fetched.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***",
            "GET must mask SmtpPassword — schema fallback on the read path (NULL column)");
        fetched.Config.Should().ContainKey("FcmServiceAccountJson").WhoseValue.Should().Be("***",
            "GET must mask FcmServiceAccountJson — schema fallback on the read path (NULL column)");
    }

    [Fact]
    public async Task SingleValidEntry_AddsToSchemaSensitiveFields_ForEncryptionAndMasking()
    {
        var adminId = await factory.CreateUserAsync("single-valid", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "SINGLE_VALID_SMTP_eeee_PROBE";
        const string fcmSentinel = "SINGLE_VALID_FCM_eeee_PROBE";

        var request = new CreatePluginInstanceRequest(
            PluginTypeId: "notifications",
            DisplayName: "single-valid override adds to schema",
            IsEnabled: false,
            Config: new Dictionary<string, string>
            {
                ["SmtpHost"] = "smtp.single-valid.example",
                ["SmtpPassword"] = smtpSentinel,
                ["FcmServiceAccountJson"] = fcmSentinel,
            });

        var created = await service.CreateInstanceAsync(adminId, request, CancellationToken.None,
            additionalSensitiveFieldNames: new[] { "SmtpPassword" });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        using var doc = JsonDocument.Parse(row.ValueJson);

        row.ValueJson.Should().NotContain(smtpSentinel,
            "SmtpPassword is in the single-valid override; it must be encrypted");
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "SmtpPassword in the instance names is encrypted");

        row.ValueJson.Should().NotContain(fcmSentinel,
            "the live schema adds FcmServiceAccountJson to the recorded instance names for encryption");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:",
            "schema-sensitive FcmServiceAccountJson is encrypted even when the instance names omit it");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().NotBeNull(
            "non-empty override means the column is written");
        var persisted = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persisted.Should().ContainSingle().And.Contain("SmtpPassword",
            "column records the instance names; the live schema contributes its own sensitive fields");

        var fetched = await service.GetInstanceAsync(adminId, created.Id, CancellationToken.None);
        fetched.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***",
            "GET must mask SmtpPassword — it is in the non-null per-instance column");
        fetched.Config.Should().ContainKey("FcmServiceAccountJson").WhoseValue.Should().Be("***",
            "schema-sensitive FcmServiceAccountJson is masked even when omitted from instance names");
    }

    [Fact]
    public async Task WhitespaceOverride_SchemaFallbackMustEncryptAtRest()
    {
        var adminId = await factory.CreateUserAsync("canary-ws-override", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();

        const string smtpSentinel = "CANARY_SMTP_ffff_PLAINTEXT_LEAK_CANARY";
        const string fcmSentinel = "CANARY_FCM_ffff_PLAINTEXT_LEAK_CANARY";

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
            additionalSensitiveFieldNames: new[] { " ", "  ", "\t" });

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == created.Id.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(smtpSentinel,
            "if NormaliseOverride is reverted to identity, SmtpPassword leaks to plaintext");
        row.ValueJson.Should().NotContain(fcmSentinel,
            "if NormaliseOverride is reverted to identity, FcmServiceAccountJson leaks to plaintext");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:",
            "SmtpPassword must be encrypted");
        doc.RootElement.GetProperty("FcmServiceAccountJson").GetString().Should().StartWith("enc:",
            "FcmServiceAccountJson must be encrypted");

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == created.Id);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "whitespace-only override must leave SensitiveFieldNamesJson NULL");
    }
}
