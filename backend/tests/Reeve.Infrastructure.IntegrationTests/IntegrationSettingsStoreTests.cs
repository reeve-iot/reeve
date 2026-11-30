using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class IntegrationSettingsStoreTests
{
    [Fact]
    public async Task Stored_secret_mismatch_leaves_the_setting_and_audit_unchanged()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Stored_secret_mismatch_leaves_the_setting_and_audit_unchanged));
        var instanceId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        await dbContext.SaveChangesAsync();
        var store = IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await store.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = "stored-value" }, ["apiToken"], now);

        var before = await store.GetRawInstanceConfigAsync(instanceId);
        var auditCount = await dbContext.AuditEntries.CountAsync();
        var outcome = await store.ReplaceStoredSecretWithReferenceAsync(
            instanceId, "apiToken", "ref:vault:home/plugin#token", "different-value", actorId, now);

        outcome.Should().Be(StoredSecretMatchOutcome.Mismatch);
        (await store.GetRawInstanceConfigAsync(instanceId)).Should().BeEquivalentTo(before);
        (await dbContext.AuditEntries.CountAsync()).Should().Be(auditCount);
    }

    [Fact]
    public async Task Stored_secret_match_replaces_the_value_and_records_a_value_free_audit_row()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Stored_secret_match_replaces_the_value_and_records_a_value_free_audit_row));
        var instanceId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        await dbContext.SaveChangesAsync();
        var store = IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await store.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = "stored-value" }, ["apiToken"], now);

        var outcome = await store.ReplaceStoredSecretWithReferenceAsync(
            instanceId, "apiToken", "ref:vault:home/plugin#token", "stored-value", actorId, now);

        outcome.Should().Be(StoredSecretMatchOutcome.Match);
        (await store.GetRawInstanceConfigAsync(instanceId))["apiToken"].Should().Be("ref:vault:home/plugin#token");
        var audit = await dbContext.AuditEntries.AsNoTracking().SingleAsync(entry => entry.EventType == "secrets.bind");
        audit.UserId.Should().Be(actorId);
        audit.Scope.Should().Be("PluginInstance");
        audit.Description.Should().Contain(instanceId.ToString());
        audit.MetadataJson.Should().Contain("apiToken").And.Contain("ref:vault:home/plugin#token")
            .And.NotContain("stored-value");
    }

    [Fact]
    public async Task Encrypted_reference_is_not_bound_as_a_stored_literal()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Encrypted_reference_is_not_bound_as_a_stored_literal));
        var instanceId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        var reference = "ref:vault:home/plugin#token";
        var protector = TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        dbContext.IntegrationSettings.Add(new IntegrationSetting(Guid.NewGuid(), instanceId.ToString("N"), "settings",
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["apiToken"] = $"enc:{protector.Protect(reference)}"
            }), now));
        await dbContext.SaveChangesAsync();
        var store = IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);

        var outcome = await store.ReplaceStoredSecretWithReferenceAsync(
            instanceId, "apiToken", "ref:vault:home/plugin#replacement", reference, actorId, now);

        outcome.Should().Be(StoredSecretMatchOutcome.AlreadyReference);
        var raw = await store.GetRawInstanceConfigAsync(instanceId);
        raw["apiToken"].Should().StartWith("enc:");
        (await dbContext.AuditEntries.CountAsync(entry => entry.EventType == "secrets.bind")).Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_binds_cannot_both_replace_the_same_stored_value()
    {
        var name = nameof(Concurrent_binds_cannot_both_replace_the_same_stored_value);
        using var firstDb = TestDbContextFactory.Create(name);
        using var secondDb = TestDbContextFactory.Create(name, ensureFresh: false);
        var instanceId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        firstDb.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        await firstDb.SaveChangesAsync();
        var firstStore = IntegrationSettingsStoreTestFactory.Create(firstDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var secondStore = IntegrationSettingsStoreTestFactory.Create(secondDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await firstStore.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = "stored-value" }, ["apiToken"], now);

        var results = await Task.WhenAll(
            firstStore.ReplaceStoredSecretWithReferenceAsync(instanceId, "apiToken", "ref:vault:home/plugin#one", "stored-value", actorId, now),
            secondStore.ReplaceStoredSecretWithReferenceAsync(instanceId, "apiToken", "ref:vault:home/plugin#two", "stored-value", actorId, now));

        results.Count(result => result == StoredSecretMatchOutcome.Match).Should().Be(1);
        results.Count(result => result is StoredSecretMatchOutcome.ConcurrentChange or StoredSecretMatchOutcome.AlreadyReference).Should().Be(1);
        secondDb.ChangeTracker.Clear();
        var saved = await secondStore.GetRawInstanceConfigAsync(instanceId);
        saved["apiToken"].Should().BeOneOf("ref:vault:home/plugin#one", "ref:vault:home/plugin#two");
        (await secondDb.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == "secrets.bind")).Should().Be(1);
    }

    [Fact]
    public async Task Bind_waits_for_the_instance_writer_and_compares_the_committed_value()
    {
        var name = nameof(Bind_waits_for_the_instance_writer_and_compares_the_committed_value);
        using var writerDb = TestDbContextFactory.Create(name);
        using var binderDb = TestDbContextFactory.Create(name, ensureFresh: false);
        using var observerDb = TestDbContextFactory.Create(name, ensureFresh: false);
        var instanceId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        writerDb.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        await writerDb.SaveChangesAsync();
        var writer = IntegrationSettingsStoreTestFactory.Create(writerDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var binder = IntegrationSettingsStoreTestFactory.Create(binderDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await writer.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = "old-value" }, ["apiToken"], now);

        var lockAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldWrite = new EfInstanceConfigWriteCoordinator(writerDb).ExecuteAsync(instanceId, async (_, _) =>
        {
            lockAcquired.SetResult();
            await releaseLock.Task;
        }, CancellationToken.None);
        await lockAcquired.Task;

        await binderDb.Database.OpenConnectionAsync();
        var binderPid = await binderDb.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        var bind = binder.ReplaceStoredSecretWithReferenceAsync(instanceId, "apiToken", "ref:vault:home/plugin#token",
            "old-value", actorId, now);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await observerDb.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE pid = {binderPid} AND wait_event_type = 'Lock'")
                       .SingleAsync(timeout.Token) == 0)
                await Task.Delay(10, timeout.Token);

            await writer.SaveInstanceConfigAsync(instanceId,
                new Dictionary<string, string> { ["apiToken"] = "new-value" }, ["apiToken"], now);
        }
        finally
        {
            releaseLock.SetResult();
        }
        await heldWrite;

        (await bind).Should().Be(StoredSecretMatchOutcome.Mismatch);
        binderDb.ChangeTracker.Clear();
        (await binder.ReadInstanceConfigAsync(instanceId)).Config["apiToken"].Should().Be("new-value");
        (await binderDb.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == "secrets.bind")).Should().Be(0);
    }

    [Fact]
    public async Task Bind_compares_plaintext_after_the_same_trim_as_plugin_reads()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Bind_compares_plaintext_after_the_same_trim_as_plugin_reads));
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        dbContext.IntegrationSettings.Add(new IntegrationSetting(Guid.NewGuid(), instanceId.ToString("N"), "settings",
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["APITOKEN"] = "  stored-value  " }), now));
        await dbContext.SaveChangesAsync();
        var store = IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);

        var outcome = await store.ReplaceStoredSecretWithReferenceAsync(instanceId, "apiToken",
            "ref:vault:home/plugin#token", "stored-value", Guid.NewGuid(), now);

        outcome.Should().Be(StoredSecretMatchOutcome.Match);
        (await store.GetRawInstanceConfigAsync(instanceId))["apiToken"].Should().Be("ref:vault:home/plugin#token");
    }

    [Fact]
    public void Constructor_throws_when_data_protection_provider_is_missing()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Constructor_throws_when_data_protection_provider_is_missing));
        var action = () => Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);

        action.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task SaveOidcAsync_protects_client_secret_at_rest()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SaveOidcAsync_protects_client_secret_at_rest));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var updatedAtUtc = DateTimeOffset.UtcNow;

        await store.SaveOidcAsync(
            new UpdateOidcSettingsRequest(
                true,
                false,
                [
                    new OidcProviderConfigurationRequest(
                        Guid.NewGuid(),
                        "Authentik",
                        "https://auth.example.com/application/o/reeve/",
                        "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                        "https://auth.example.com/application/o/authorize/",
                        "https://auth.example.com/application/o/token/",
                        "reeve-client",
                        "super-secret",
                        "openid profile email",
                        "/api/auth/oidc/callback",
                        true,
                        false,
                        null)
                ]),
            updatedAtUtc);

        dbContext.IntegrationSettings.Should().ContainSingle(setting => setting.IntegrationKey == "oidc" && !setting.ValueJson.Contains("super-secret", StringComparison.Ordinal));

        var oidc = await store.GetOidcResponseAsync();

        oidc.Providers.Should().ContainSingle(provider => provider.Name == "Authentik" && provider.HasClientSecret);
    }

    [Fact]
    public async Task SaveOidcAsync_reports_unreadable_secret_and_preserves_ciphertext_when_not_reentered()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SaveOidcAsync_reports_unreadable_secret_and_preserves_ciphertext_when_not_reentered));
        var providerId = Guid.NewGuid();
        var writer = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        UpdateOidcSettingsRequest Request(string name, string? secret) => new(true, false,
        [new OidcProviderConfigurationRequest(providerId, name, "https://idp.example/", null,
            "https://idp.example/authorize", "https://idp.example/token", "client", secret,
            "openid", "/callback", true, false, null)]);
        await writer.SaveOidcAsync(Request("Before", "private-client-secret"), DateTimeOffset.UtcNow);
        var original = dbContext.IntegrationSettings.Single(row => row.IntegrationKey == "oidc").ValueJson;

        var reader = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        (await reader.GetOidcResponseAsync()).Providers.Should().ContainSingle()
            .Which.HasClientSecret.Should().BeFalse("an unreadable secret reads as absent instead of failing every sign-in path");
        await reader.SaveOidcAsync(Request("After", null), DateTimeOffset.UtcNow);
        dbContext.ChangeTracker.Clear();
        var saved = dbContext.IntegrationSettings.Single(row => row.IntegrationKey == "oidc").ValueJson;
        using var beforeJson = System.Text.Json.JsonDocument.Parse(original);
        using var afterJson = System.Text.Json.JsonDocument.Parse(saved);
        afterJson.RootElement.GetProperty("providers")[0].GetProperty("clientSecret").GetString()
            .Should().Be(beforeJson.RootElement.GetProperty("providers")[0].GetProperty("clientSecret").GetString());
        afterJson.RootElement.GetProperty("providers")[0].GetProperty("name").GetString().Should().Be("After");
    }

    [Fact]
    public async Task Unreadable_instance_secret_is_only_masked_for_edit_and_a_masked_save_preserves_its_ciphertext()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Unreadable_instance_secret_is_only_masked_for_edit_and_a_masked_save_preserves_its_ciphertext));
        var instanceId = Guid.NewGuid();
        var writer = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await writer.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["apiToken"] = "private-value" }, ["apiToken"], DateTimeOffset.UtcNow);
        var ciphertext = dbContext.IntegrationSettings.Single().ValueJson;

        var reader = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var sharedRead = () => reader.GetInstanceConfigAsync(instanceId);
        await sharedRead.Should().ThrowAsync<InvalidOperationException>().WithMessage("*apiToken*");
        var config = (await reader.GetInstanceConfigForEditAsync(instanceId)).Config;
        config["apiToken"].Should().Be("***");
        await reader.SaveInstanceConfigAsync(instanceId, config, ["apiToken"], DateTimeOffset.UtcNow);

        dbContext.ChangeTracker.Clear();
        using var originalJson = System.Text.Json.JsonDocument.Parse(ciphertext);
        using var savedJson = System.Text.Json.JsonDocument.Parse(dbContext.IntegrationSettings.Single().ValueJson);
        savedJson.RootElement.GetProperty("apiToken").GetString()
            .Should().Be(originalJson.RootElement.GetProperty("apiToken").GetString());
    }

    [Fact]
    public async Task Secret_reference_is_persisted_as_a_reference_and_kept_by_a_masked_write()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Secret_reference_is_persisted_as_a_reference_and_kept_by_a_masked_write));
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var instance = new PluginInstance(instanceId, "plugin.test", "Instance", true, now);
        dbContext.PluginInstances.Add(instance);
        await dbContext.SaveChangesAsync();
        var store = IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var reference ="ref:vault:home/plugin#token@3";
        await store.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = reference },
            ["apiToken"], now);

        var raw = await store.GetRawInstanceConfigAsync(instanceId);
        raw["apiToken"].Should().Be(reference);
        dbContext.IntegrationSettings.Single().ValueJson.Should().Contain(reference);

        await store.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = "***" },
            ["apiToken"], now);
        (await store.GetRawInstanceConfigAsync(instanceId))["apiToken"].Should().Be(reference);

    }

    private static ResolvedIntegrationSettingsStore PluginFacingStore(
        IntegrationSettingsStore inner, ISecretResolver resolver, params PluginConfigField[] schema)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns("plugin.test");
        factory.ConfigurationSchema.Returns(schema);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { ["plugin.test"] = factory },
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        return new ResolvedIntegrationSettingsStore(inner, resolver, Substitute.For<IAuditWriter>(), registry);
    }

    [Fact]
    public async Task Plugin_read_resolves_a_reference_in_a_field_only_the_schema_marks_sensitive()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Plugin_read_resolves_a_reference_in_a_field_only_the_schema_marks_sensitive));
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        await dbContext.SaveChangesAsync();
        var inner = IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await inner.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = "ref:vault:home/plugin#token" },
            ["apiToken"], now);
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync("vault:home/plugin#token", Arg.Any<CancellationToken>()).Returns(new SecretValue("resolved"));
        var store = PluginFacingStore(inner, resolver,
            new PluginConfigField("apiToken", "API token", PluginConfigFieldType.Text, false, true, null, null));

        (await store.GetInstanceConfigAsync(instanceId))["apiToken"].Should().Be("resolved");
    }

    [Fact]
    public async Task Plugin_write_cannot_replace_a_reference_but_a_resolved_literal_write_back_keeps_it()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Plugin_write_cannot_replace_a_reference_but_a_resolved_literal_write_back_keeps_it));
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        const string reference = "ref:vault:home/plugin#token";
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        await dbContext.SaveChangesAsync();
        var inner = IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await inner.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = reference }, ["apiToken"], now);
        var provider = Substitute.For<ISecretResolver>();
        provider.ResolveAsync("vault:home/plugin#token", Arg.Any<CancellationToken>()).Returns(new SecretValue("resolved"));
        var cache = new CachedSecretResolver(provider, new Reeve.Infrastructure.Observability.KnownSecretRegistry(), new NullSecretResolutionFailureAuditor());
        await cache.ResolveAsync("vault:home/plugin#token");
        var store = PluginFacingStore(inner, cache,
            new PluginConfigField("apiToken", "API token", PluginConfigFieldType.Text, false, true, null, null));

        var replace = async () => await store.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["apiToken"] = "plugin-chosen-literal" }, ["apiToken"], now);
        await replace.Should().ThrowAsync<InvalidOperationException>();
        (await inner.GetRawInstanceConfigAsync(instanceId))["apiToken"].Should().Be(reference);

        await store.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["apiToken"] = "resolved" }, ["apiToken"], now);
        (await inner.GetRawInstanceConfigAsync(instanceId))["apiToken"].Should().Be(reference);
    }

    [Fact]
    public async Task A_plugin_write_racing_an_operator_bind_cannot_overwrite_the_bound_reference()
    {
        var name = nameof(A_plugin_write_racing_an_operator_bind_cannot_overwrite_the_bound_reference);
        using var operatorDb = TestDbContextFactory.Create(name);
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        const string reference = "ref:vault:home/plugin#token";
        operatorDb.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, now));
        await operatorDb.SaveChangesAsync();
        var operatorStore = IntegrationSettingsStoreTestFactory.Create(operatorDb, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        await operatorStore.SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = "old-literal" }, ["apiToken"], now);
        using var pluginDb = TestDbContextFactory.Create(name, ensureFresh: false);
        var pluginStore = PluginFacingStore(
            IntegrationSettingsStoreTestFactory.Create(pluginDb, TestDbContextFactory.DataProtectionProvider,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<ISecretResolver>(),
            new PluginConfigField("apiToken", "API token", PluginConfigFieldType.Text, false, true, null, null));
        var bound = new TaskCompletionSource();
        var commit = new TaskCompletionSource();

        var bind = new EfInstanceConfigWriteCoordinator(operatorDb).ExecuteAsync(instanceId, async (_, ct) =>
        {
            await operatorStore.SaveRawInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["apiToken"] = reference }, ["apiToken"], now, ct);
            bound.SetResult();
            await commit.Task;
        }, CancellationToken.None);
        await bound.Task;
        var pluginWrite = pluginStore.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["apiToken"] = "plugin-literal" }, ["apiToken"], now);
        await WaitUntilASessionWaitsOnALockAsync(name);
        commit.SetResult();
        await bind;

        Func<Task> awaitPluginWrite = () => pluginWrite;
        await awaitPluginWrite.Should().ThrowAsync<InvalidOperationException>();
        pluginDb.ChangeTracker.Clear();
        (await IntegrationSettingsStoreTestFactory.Create(pluginDb, TestDbContextFactory.DataProtectionProvider,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance)
            .GetRawInstanceConfigAsync(instanceId))["apiToken"].Should().Be(reference);
    }

    private static async Task WaitUntilASessionWaitsOnALockAsync(string testName)
    {
        await using var connection = new Npgsql.NpgsqlConnection(TestDbContextFactory.ConnectionStringForTestDatabase(testName));
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            await using var command = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
            if ((long)(await command.ExecuteScalarAsync())! > 0) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("The plugin write never blocked behind the open bind.");
    }

    [Fact]
    public async Task SaveOidcAsync_persists_DisableLocalLogin_and_UseIdpRoles()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SaveOidcAsync_persists_DisableLocalLogin_and_UseIdpRoles));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var updatedAtUtc = DateTimeOffset.UtcNow;

        var request = new UpdateOidcSettingsRequest(
            true,
            true,
            [
                new OidcProviderConfigurationRequest(
                    Guid.NewGuid(),
                    "Keycloak",
                    "https://keycloak.example.com/realms/reeve",
                    null,
                    "https://keycloak.example.com/realms/reeve/protocol/openid-connect/auth",
                    "https://keycloak.example.com/realms/reeve/protocol/openid-connect/token",
                    "client-id",
                    "secret",
                    "openid",
                    "/callback",
                    true,
                    true,
                    "custom_roles")
            ]);

        await store.SaveOidcAsync(request, updatedAtUtc);

        var response = await store.GetOidcResponseAsync();

        response.Enabled.Should().BeTrue();
        response.DisableLocalLogin.Should().BeTrue();
        response.Providers.Should().HaveCount(1);
        var provider = response.Providers.First();
        provider.Name.Should().Be("Keycloak");
        provider.UseIdpRoles.Should().BeTrue();
        provider.RolesClaimName.Should().Be("custom_roles");
    }
}
