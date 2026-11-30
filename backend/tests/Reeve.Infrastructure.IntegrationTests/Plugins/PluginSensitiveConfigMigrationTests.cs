using System.Text.Json;
using System.Data.Common;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginSensitiveConfigMigrationTests
{
    [Fact]
    public async Task Activation_migration_encrypts_plaintext_sensitive_values_and_preserves_existing_forms()
    {
        using var db = TestDbContextFactory.Create(nameof(Activation_migration_encrypts_plaintext_sensitive_values_and_preserves_existing_forms));
        var now = DateTimeOffset.UtcNow;
        var migratedId = Guid.NewGuid();
        var otherTypeId = Guid.NewGuid();
        db.PluginInstances.AddRange(
            new PluginInstance(migratedId, "test.plugin", "Migrated", false, now),
            new PluginInstance(otherTypeId, "other.plugin", "Other", false, now));
        db.IntegrationSettings.AddRange(
            Row(migratedId, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["WebhookUrl"] = "https://secret.example/hook",
                ["StreamUrl"] = "enc:" + TestDbContextFactory.DataProtectionProvider
                    .CreateProtector("Reeve.Integrations.Settings").Protect("already-protected"),
                ["VendorPackSources"] = "ref:vault:home#sources",
                ["ordinary"] = "visible",
            }), now),
            Row(otherTypeId, "{\"WebhookUrl\":\"unrelated\"}", now));
        await db.SaveChangesAsync();

        var migrator = new PluginSensitiveConfigMigrator(
            db,
            TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSensitiveConfigMigrator>.Instance);
        await migrator.EncryptAsync("test.plugin", ["WebhookUrl", "StreamUrl", "VendorPackSources"], CancellationToken.None);

        db.ChangeTracker.Clear();
        var migrated = await db.IntegrationSettings.AsNoTracking().SingleAsync(row => row.IntegrationKey == migratedId.ToString("N"));
        var firstSettingsUpdatedAt = migrated.UpdatedAtUtc;
        var firstInstanceUpdatedAt = await db.PluginInstances.AsNoTracking().Where(row => row.Id == migratedId)
            .Select(row => row.UpdatedAtUtc).SingleAsync();
        using var json = JsonDocument.Parse(migrated.ValueJson);
        var webhook = json.RootElement.GetProperty("WebhookUrl").GetString()!;
        webhook.Should().StartWith("enc:");
        webhook.Should().NotContain("https://secret.example/hook");
        var protector = TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        protector.Unprotect(webhook[4..]).Should().Be("https://secret.example/hook");
        var streamUrl = json.RootElement.GetProperty("StreamUrl").GetString()!;
        streamUrl.Should().StartWith("enc:");
        protector.Unprotect(streamUrl[4..]).Should().Be("already-protected");
        json.RootElement.GetProperty("VendorPackSources").GetString().Should().Be("ref:vault:home#sources");
        json.RootElement.GetProperty("ordinary").GetString().Should().Be("visible");
        (await db.IntegrationSettings.AsNoTracking().SingleAsync(row => row.IntegrationKey == otherTypeId.ToString("N")))
            .ValueJson.Should().Contain("unrelated");

        await migrator.EncryptAsync("test.plugin", ["WebhookUrl", "StreamUrl", "VendorPackSources"], CancellationToken.None);
        (await db.IntegrationSettings.AsNoTracking().SingleAsync(row => row.Id == migrated.Id)).UpdatedAtUtc.Should().Be(firstSettingsUpdatedAt);
        (await db.PluginInstances.AsNoTracking().Where(row => row.Id == migratedId).Select(row => row.UpdatedAtUtc).SingleAsync())
            .Should().Be(firstInstanceUpdatedAt);
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance);
        (await store.GetInstanceConfigAsync(migratedId))["WebhookUrl"].Should().Be("https://secret.example/hook");
    }

    [Fact]
    public async Task Instance_migration_leaves_a_stored_reference_in_a_newly_sensitive_field_untouched()
    {
        using var db = TestDbContextFactory.Create(nameof(Instance_migration_leaves_a_stored_reference_in_a_newly_sensitive_field_untouched));
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.PluginInstances.Add(new PluginInstance(instanceId, "test.reference", "Reference", false, now));
        db.IntegrationSettings.Add(Row(instanceId, "{\"WebhookUrl\":\"ref:vault:home#hook\",\"host\":\"visible\"}", now));
        await db.SaveChangesAsync();

        await new PluginSensitiveConfigMigrator(db, TestDbContextFactory.DataProtectionProvider,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSensitiveConfigMigrator>.Instance)
            .EncryptInstanceAsync(instanceId, "test.reference", ["WebhookUrl"], CancellationToken.None);

        db.ChangeTracker.Clear();
        var stored = await db.IntegrationSettings.AsNoTracking().SingleAsync(row => row.IntegrationKey == instanceId.ToString("N"));
        using var json = JsonDocument.Parse(stored.ValueJson);
        json.RootElement.GetProperty("WebhookUrl").GetString().Should().Be("ref:vault:home#hook");
        json.RootElement.GetProperty("host").GetString().Should().Be("visible");
        (await db.PluginInstances.AsNoTracking().SingleAsync(row => row.Id == instanceId))
            .SensitiveFieldNamesJson.Should().Contain("WebhookUrl");
    }

    [Fact]
    public async Task Concurrent_replica_migrations_converge_on_one_readable_ciphertext()
    {
        var testName = nameof(Concurrent_replica_migrations_converge_on_one_readable_ciphertext);
        using var firstDb = TestDbContextFactory.Create(testName);
        using var secondDb = TestDbContextFactory.Create(testName, ensureFresh: false);
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        firstDb.PluginInstances.Add(new PluginInstance(instanceId, "test.concurrent", "Concurrent", false, now));
        firstDb.IntegrationSettings.Add(Row(instanceId, "{\"WebhookUrl\":\"parallel-secret\"}", now));
        await firstDb.SaveChangesAsync();

        var first = new PluginSensitiveConfigMigrator(firstDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSensitiveConfigMigrator>.Instance);
        var second = new PluginSensitiveConfigMigrator(secondDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSensitiveConfigMigrator>.Instance);
        await Task.WhenAll(
            first.EncryptAsync("test.concurrent", ["WebhookUrl"], CancellationToken.None),
            second.EncryptAsync("test.concurrent", ["WebhookUrl"], CancellationToken.None));

        firstDb.ChangeTracker.Clear();
        var config = await Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                firstDb, TestDbContextFactory.DataProtectionProvider,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance)
            .GetInstanceConfigAsync(instanceId);
        config["WebhookUrl"].Should().Be("parallel-secret");
    }

    [Fact]
    public async Task Stale_replica_save_keeps_newly_sensitive_field_encrypted()
    {
        var testName = nameof(Stale_replica_save_keeps_newly_sensitive_field_encrypted);
        using var currentDb = TestDbContextFactory.Create(testName);
        using var staleDb = TestDbContextFactory.Create(testName, ensureFresh: false);
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        currentDb.PluginInstances.Add(new PluginInstance(instanceId, "test.upgraded", "Upgraded", false, now));
        currentDb.IntegrationSettings.Add(Row(instanceId, "{\"WebhookUrl\":\"pre-upgrade-secret\",\"host\":\"before\"}", now));
        await currentDb.SaveChangesAsync();
        (await staleDb.PluginInstances.AsNoTracking().SingleAsync(instance => instance.Id == instanceId))
            .SensitiveFieldNamesJson.Should().BeNull();
        await staleDb.IntegrationSettings.SingleAsync(row => row.IntegrationKey == instanceId.ToString("N"));

        await new PluginSensitiveConfigMigrator(currentDb, TestDbContextFactory.DataProtectionProvider,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSensitiveConfigMigrator>.Instance)
            .EncryptAsync("test.upgraded", ["WebhookUrl"], CancellationToken.None);

        var oldSchemaWriter = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            staleDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance);
        await oldSchemaWriter.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["WebhookUrl"] = "pre-upgrade-secret", ["host"] = "after" },
            [], now.AddMinutes(1));

        staleDb.ChangeTracker.Clear();
        var stored = await staleDb.IntegrationSettings.AsNoTracking().SingleAsync(row => row.IntegrationKey == instanceId.ToString("N"));
        using var json = JsonDocument.Parse(stored.ValueJson);
        json.RootElement.GetProperty("WebhookUrl").GetString().Should().StartWith("enc:");
        (await oldSchemaWriter.GetInstanceConfigAsync(instanceId))["WebhookUrl"].Should().Be("pre-upgrade-secret");
    }

    [Fact]
    public async Task An_old_schema_save_waits_for_the_instance_lock_then_keeps_the_new_secret_encrypted()
    {
        var testName = nameof(An_old_schema_save_waits_for_the_instance_lock_then_keeps_the_new_secret_encrypted);
        using var lockDb = TestDbContextFactory.Create(testName);
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        lockDb.PluginInstances.Add(new PluginInstance(instanceId, "test.locked", "Locked", false, now));
        lockDb.IntegrationSettings.Add(Row(instanceId, "{\"WebhookUrl\":\"before-migration\"}", now));
        await lockDb.SaveChangesAsync();

        await using var migrationTransaction = await lockDb.Database.BeginTransactionAsync();
        var lockedInstance = await lockDb.PluginInstances
            .FromSql($"SELECT * FROM integration.plugin_instances WHERE \"Id\" = {instanceId} FOR NO KEY UPDATE")
            .AsNoTracking().SingleAsync();
        var instance = await lockDb.PluginInstances.SingleAsync(row => row.Id == instanceId);
        instance.SetSensitiveFieldNamesJson("[\"WebhookUrl\"]", now.AddSeconds(1));
        var row = await lockDb.IntegrationSettings.SingleAsync(item => item.IntegrationKey == instanceId.ToString("N"));
        var protector = TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        row.UpdateValue(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["WebhookUrl"] = "enc:" + protector.Protect("before-migration"),
        }), now.AddSeconds(1));
        await lockDb.SaveChangesAsync();

        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writerDb = TestDbContextFactory.Create(testName, ensureFresh: false, interceptors: [new InstanceLockQueryStarted(queryStarted)]);
        var writer = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            writerDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance);
        var save = writer.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["WebhookUrl"] = "before-migration" }, [], now.AddSeconds(2));
        await queryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        save.IsCompleted.Should().BeFalse("the writer must wait for the locked instance row");

        await migrationTransaction.CommitAsync();
        await save;
        writerDb.ChangeTracker.Clear();
        var saved = await writerDb.IntegrationSettings.AsNoTracking().SingleAsync(item => item.IntegrationKey == instanceId.ToString("N"));
        using var stored = JsonDocument.Parse(saved.ValueJson);
        var encrypted = stored.RootElement.GetProperty("WebhookUrl").GetString()!;
        encrypted.Should().StartWith("enc:");
        protector.Unprotect(encrypted[4..]).Should().Be("before-migration");
        lockedInstance.Id.Should().Be(instanceId);
    }

    [Fact]
    public async Task Instance_migration_waits_for_the_instance_row_lock_before_reading_settings()
    {
        var testName = nameof(Instance_migration_waits_for_the_instance_row_lock_before_reading_settings);
        using var lockDb = TestDbContextFactory.Create(testName);
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        lockDb.PluginInstances.Add(new PluginInstance(instanceId, "test.migration-lock", "Locked", false, now));
        lockDb.IntegrationSettings.Add(Row(instanceId, "{\"WebhookUrl\":\"lock-secret\"}", now));
        await lockDb.SaveChangesAsync();

        await using var heldTransaction = await lockDb.Database.BeginTransactionAsync();
        await lockDb.PluginInstances
            .FromSql($"SELECT * FROM integration.plugin_instances WHERE \"Id\" = {instanceId} FOR NO KEY UPDATE")
            .AsNoTracking().SingleAsync();

        var migrationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settingsReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var migrationDb = TestDbContextFactory.Create(testName, ensureFresh: false,
            interceptors: [new MigrationLockProgress(migrationStarted, settingsReadStarted)]);
        var migrator = new PluginSensitiveConfigMigrator(migrationDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSensitiveConfigMigrator>.Instance);
        var migration = migrator.EncryptInstanceAsync(instanceId, "test.migration-lock", ["WebhookUrl"], CancellationToken.None);

        await migrationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.WhenAny(settingsReadStarted.Task, Task.Delay(TimeSpan.FromSeconds(1)));
        settingsReadStarted.Task.IsCompleted.Should().BeFalse(
            "the migration cannot inspect or update settings until it owns the instance-row lock");
        migration.IsCompleted.Should().BeFalse("the no-key-update lock conflicts with the held instance lock");

        await heldTransaction.CommitAsync();
        await migration;
        migrationDb.ChangeTracker.Clear();
        var stored = await migrationDb.IntegrationSettings.AsNoTracking()
            .SingleAsync(row => row.IntegrationKey == instanceId.ToString("N"));
        using var json = JsonDocument.Parse(stored.ValueJson);
        var encrypted = json.RootElement.GetProperty("WebhookUrl").GetString()!;
        encrypted.Should().StartWith("enc:");
        TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings")
            .Unprotect(encrypted[4..]).Should().Be("lock-secret");
    }

    [Fact]
    public async Task A_malformed_instance_row_does_not_block_migration_of_other_instances()
    {
        using var db = TestDbContextFactory.Create(nameof(A_malformed_instance_row_does_not_block_migration_of_other_instances));
        var now = DateTimeOffset.UtcNow;
        var malformedId = Guid.NewGuid();
        var validId = Guid.NewGuid();
        db.PluginInstances.AddRange(
            new PluginInstance(malformedId, "test.partial", "Malformed", false, now),
            new PluginInstance(validId, "test.partial", "Valid", false, now));
        db.IntegrationSettings.AddRange(Row(malformedId, "{\"WebhookUrl\":42}", now), Row(validId, "{\"WebhookUrl\":\"secret\"}", now));
        await db.SaveChangesAsync();

        await new PluginSensitiveConfigMigrator(db, TestDbContextFactory.DataProtectionProvider,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSensitiveConfigMigrator>.Instance)
            .EncryptAsync("test.partial", ["WebhookUrl"], CancellationToken.None);

        db.ChangeTracker.Clear();
        var valid = await db.IntegrationSettings.AsNoTracking().SingleAsync(row => row.IntegrationKey == validId.ToString("N"));
        using var json = JsonDocument.Parse(valid.ValueJson);
        var encrypted = json.RootElement.GetProperty("WebhookUrl").GetString()!;
        encrypted.Should().StartWith("enc:");
        TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings")
            .Unprotect(encrypted[4..]).Should().Be("secret");
    }

    private static IntegrationSetting Row(Guid instanceId, string value, DateTimeOffset now) =>
        new(Guid.NewGuid(), instanceId.ToString("N"), "settings", value, now);

    private sealed class InstanceLockQueryStarted(TaskCompletionSource started) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("integration.plugin_instances", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("FOR NO KEY UPDATE", StringComparison.OrdinalIgnoreCase))
                started.TrySetResult();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class MigrationLockProgress(TaskCompletionSource migrationStarted, TaskCompletionSource settingsReadStarted)
        : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("integration.plugin_instances", StringComparison.OrdinalIgnoreCase))
                migrationStarted.TrySetResult();
            if (command.CommandText.Contains("integration.integration_settings", StringComparison.OrdinalIgnoreCase))
                settingsReadStarted.TrySetResult();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
