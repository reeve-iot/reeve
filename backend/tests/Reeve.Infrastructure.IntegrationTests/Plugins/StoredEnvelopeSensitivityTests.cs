using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class StoredEnvelopeSensitivityTests
{
    private const string Secret = "stored-envelope-secret-value";

    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static async Task<(ReeveDbContext Db, IntegrationSettingsStore Store, Guid InstanceId)> SeedAsync(string testName)
    {
        var db = TestDbContextFactory.Create(testName);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "plugin.not-loaded", "Not loaded", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        await store.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["host"] = "plain-host.test", ["apiKey"] = Secret },
            ["apiKey"], DateTimeOffset.UtcNow);
        return (db, store, instanceId);
    }

    [Fact]
    public async Task A_save_by_a_caller_that_does_not_name_the_field_keeps_and_encrypts_it()
    {
        var (db, store, instanceId) = await SeedAsync(nameof(A_save_by_a_caller_that_does_not_name_the_field_keeps_and_encrypts_it));
        using var _ = db;
        var original = (await store.ReadInstanceConfigAsync(instanceId)).Config["apiKey"];

        await store.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["host"] = "plain-host.test", ["apiKey"] = "***" }, null, DateTimeOffset.UtcNow);
        (await store.ReadInstanceConfigAsync(instanceId)).Config["apiKey"].Should().Be(original, "the mask returns the stored secret");

        await store.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["host"] = "plain-host.test", ["apiKey"] = "rotated-secret" }, null, DateTimeOffset.UtcNow);
        var rawJson = db.IntegrationSettings.AsNoTracking()
            .Single(row => row.IntegrationKey == instanceId.ToString("N") && row.SettingKey == "settings").ValueJson;
        rawJson.Should().NotContain("rotated-secret", "a field once encrypted is never written back as plaintext");
        (await store.ReadInstanceConfigAsync(instanceId)).Config["apiKey"].Should().Be("rotated-secret");
    }

    [Fact]
    public async Task A_stored_null_value_does_not_stop_later_saves_of_the_instance()
    {
        using var db = TestDbContextFactory.Create(nameof(A_stored_null_value_does_not_stop_later_saves_of_the_instance));
        var instanceId = Guid.NewGuid();
        db.IntegrationSettings.Add(new IntegrationSetting(Guid.NewGuid(), instanceId.ToString("N"), "settings",
            """{"host":"h1","note":null}""", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);

        await store.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["host"] = "h2", ["apiKey"] = "new-secret" }, ["apiKey"], DateTimeOffset.UtcNow);

        var read = (await store.ReadInstanceConfigAsync(instanceId)).Config;
        read["host"].Should().Be("h2");
        read["apiKey"].Should().Be("new-secret");
    }

    [Fact]
    public async Task An_oidc_secret_that_becomes_readable_and_is_lost_again_is_reported_again()
    {
        using var db = TestDbContextFactory.Create(nameof(An_oidc_secret_that_becomes_readable_and_is_lost_again_is_reported_again));
        var providerId = Guid.NewGuid();
        var request = new Reeve.Contracts.UpdateOidcSettingsRequest(true, false,
            [new Reeve.Contracts.OidcProviderConfigurationRequest(providerId, "Keycloak South", "https://idp.example/", null,
                "https://idp.example/authorize", "https://idp.example/token", "client", "oidc-secret",
                "openid", "/callback", true, false, null)]);
        var log = new CapturingLogger();
        var lost = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), log);
        var healthy = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider, log);
        await healthy.SaveOidcAsync(request, DateTimeOffset.UtcNow);

        await lost.GetOidcAsync();
        await healthy.GetOidcAsync();
        await lost.GetOidcAsync();

        log.Messages.Should().HaveCount(2, "a secret readable in between makes the next loss a new event");
    }

    [Fact]
    public async Task Diagnostics_never_shows_the_plaintext_of_an_encrypted_field_without_the_plugin_type()
    {
        var (db, store, instanceId) = await SeedAsync(nameof(Diagnostics_never_shows_the_plaintext_of_an_encrypted_field_without_the_plugin_type));
        using var _ = db;
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetHealthSnapshot(instanceId)
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, null, null));
        var service = new PluginDiagnosticsService(db, EmptyRegistry(), manager, store,
            Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Options.Create(new PluginsOptions()),
            Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>(), NullLogger<PluginDiagnosticsService>.Instance);

        var payload = await service.BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        payload.ConfigRedacted["apiKey"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        payload.ConfigRedacted["host"]!.GetValue<string>().Should().Be("plain-host.test");
    }

    [Fact]
    public async Task An_unreadable_oidc_secret_is_reported_once_per_provider_naming_it()
    {
        using var db = TestDbContextFactory.Create(nameof(An_unreadable_oidc_secret_is_reported_once_per_provider_naming_it));
        var providerId = Guid.NewGuid();
        var writer = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        await writer.SaveOidcAsync(new Reeve.Contracts.UpdateOidcSettingsRequest(true, false,
            [new Reeve.Contracts.OidcProviderConfigurationRequest(providerId, "Keycloak North", "https://idp.example/", null,
                "https://idp.example/authorize", "https://idp.example/token", "client", "oidc-secret",
                "openid", "/callback", true, false, null)]), DateTimeOffset.UtcNow);
        var log = new CapturingLogger();
        var reader = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), log);

        await reader.GetOidcAsync();
        await reader.GetOidcAsync();

        log.Messages.Should().ContainSingle().Which.Should().Contain("OIDC").And.Contain("Keycloak North");
    }

    private sealed class CapturingLogger : ILogger<IntegrationSettingsStore>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }
}
