using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDiagnosticsServiceTests
{
    [Fact]
    public async Task BuildAsync_returns_the_injected_replica_identity()
    {
        var instanceId = Guid.NewGuid();
        var dbName = $"diagnostics-replica-{Guid.NewGuid():N}";
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options);
        db.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Test", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("diagnostics-replica-test-9f6");
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetHealthSnapshot(instanceId)
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, null, null));
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db,
            DataProtectionProvider.Create(nameof(PluginDiagnosticsServiceTests)),
            NullLogger<IntegrationSettingsStore>.Instance);
        var service = new PluginDiagnosticsService(
            db,
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            instanceManager,
            settingsStore,
            Substitute.For<IAuthorizationService>(),
            Options.Create(new PluginsOptions()),
            identity,
            NullLogger<PluginDiagnosticsService>.Instance);

        var response = await service.BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        response.ReplicaId.Should().Be("diagnostics-replica-test-9f6");
    }

    [Fact]
    public async Task BuildAsync_redacts_the_sensitive_names_recorded_on_the_instance()
    {
        var instanceId = Guid.NewGuid();
        var dbName = $"diagnostics-instance-redaction-{Guid.NewGuid():N}";
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options);
        var instance = new PluginInstance(instanceId, "plugin.test", "Test", true, DateTimeOffset.UtcNow);
        instance.SetSensitiveFieldNamesJson("[\"FlowToken\"]", DateTimeOffset.UtcNow);
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync();

        var factory = Substitute.For<IPluginFactory>();
        factory.DisplayName.Returns("Test plugin");
        factory.ConfigurationSchema.Returns(Array.Empty<PluginConfigField>());
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var settings = new IntegrationSettingsStore(
            db, DataProtectionProvider.Create(nameof(BuildAsync_redacts_the_sensitive_names_recorded_on_the_instance)),
            NullLogger<IntegrationSettingsStore>.Instance, new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            new Reeve.Infrastructure.Tests.Fakes.InMemoryInstanceConfigWriteCoordinator(db),
            new Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter());
        await settings.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["FlowToken"] = "diagnostic-secret" }, ["FlowToken"], DateTimeOffset.UtcNow);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetHealthSnapshot(instanceId)
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, null, null));
        var service = new PluginDiagnosticsService(
            db, registry, manager, settings, Substitute.For<IAuthorizationService>(), Options.Create(new PluginsOptions()),
            Substitute.For<IReplicaIdentity>(), NullLogger<PluginDiagnosticsService>.Instance);

        var response = await service.BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        response.ConfigRedacted["FlowToken"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
    }

    [Fact]
    public void RedactInPlace_replaces_flat_sensitive_field()
    {
        var schema = new[]
        {
            new PluginConfigField("api_key", "API Key", PluginConfigFieldType.Text, true, true, null, null),
            new PluginConfigField("timeout", "Timeout (s)", PluginConfigFieldType.Integer, false, false, "30", null),
        };
        var obj = new JsonObject { ["api_key"] = JsonValue.Create("secret-12345"), ["timeout"] = JsonValue.Create(30) };

        var sensitiveSet = SensitiveSet(schema);
        PluginDiagnosticsService.RedactInPlace(obj, sensitiveSet);

        obj["api_key"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        obj["timeout"]!.GetValue<int>().Should().Be(30);
    }

    [Fact]
    public void RedactInPlace_replaces_nested_sensitive_leaf()
    {
        var schema = new[]
        {
            new PluginConfigField("credentials", "Credentials", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("password", "Password", PluginConfigFieldType.Password, true, true, null, null),
        };
        var obj = new JsonObject
        {
            ["credentials"] = new JsonObject { ["username"] = JsonValue.Create("admin"), ["password"] = JsonValue.Create("super-secret") },
        };

        var sensitiveSet = SensitiveSet(schema);
        PluginDiagnosticsService.RedactInPlace(obj, sensitiveSet);

        var nested = obj["credentials"]!.AsObject();
        nested["username"]!.GetValue<string>().Should().Be("admin");
        nested["password"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
    }

    [Fact]
    public void RedactInPlace_replaces_every_element_in_array()
    {
        var schema = new[]
        {
            new PluginConfigField("token", "OAuth Token", PluginConfigFieldType.Text, true, true, null, null),
        };
        var obj = new JsonObject
        {
            ["tokens"] = new JsonArray
            {
                new JsonObject { ["token"] = JsonValue.Create("token-1"), ["scope"] = JsonValue.Create("read") },
                new JsonObject { ["token"] = JsonValue.Create("token-2"), ["scope"] = JsonValue.Create("write") },
            },
        };

        var sensitiveSet = SensitiveSet(schema);
        PluginDiagnosticsService.RedactInPlace(obj, sensitiveSet);

        var arr = obj["tokens"]!.AsArray();
        arr.Count.Should().Be(2);
        arr[0]!.AsObject()["token"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        arr[0]!.AsObject()["scope"]!.GetValue<string>().Should().Be("read");
        arr[1]!.AsObject()["token"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        arr[1]!.AsObject()["scope"]!.GetValue<string>().Should().Be("write");
    }

    [Fact]
    public void RedactInPlace_handles_five_different_sensitive_field_types()
    {
        var schema = new[]
        {
            new PluginConfigField("api_secret", "API Secret", PluginConfigFieldType.Text, true, true, null, null),
            new PluginConfigField("port_code", "Port Code (integer)", PluginConfigFieldType.Integer, true, true, null, null),
            new PluginConfigField("password_blob", "Password Blob", PluginConfigFieldType.Password, true, true, null, null),
            new PluginConfigField("oauth_token", "OAuth Token", PluginConfigFieldType.LargeText, true, true, null, null),
            new PluginConfigField("hmac_key", "HMAC Key", PluginConfigFieldType.Text, true, true, null, null),
        };
        var config = new Dictionary<string, string>
        {
            ["api_secret"] = "secret-abc123",
            ["port_code"] = "8080",
            ["password_blob"] = "pass@word#123",
            ["oauth_token"] = "oauth2_token_xyz",
            ["hmac_key"] = "hmac_secret_key",
        };

        var redacted = PluginDiagnosticsService.RedactConfig(config, schema, null, new HashSet<string>());

        foreach (var entry in redacted)
        {
            entry.Value!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        }
    }

    [Fact]
    public void RedactConfig_redacts_a_field_only_the_instance_marked_sensitive()
    {
        var schema = new[] { new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, false, true, null, null) };
        var config = new Dictionary<string, string> { ["Password"] = "pw", ["ApiToken"] = "flow-secret", ["Host"] = "h" };

        var redacted = PluginDiagnosticsService.RedactConfig(config, schema, "[\"ApiToken\"]", new HashSet<string>());

        redacted["ApiToken"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        redacted["Password"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        redacted["Host"]!.GetValue<string>().Should().Be("h");
    }

    [Fact]
    public void RedactInPlace_is_case_insensitive()
    {
        var schema = new[]
        {
            new PluginConfigField("api_key", "API Key", PluginConfigFieldType.Text, true, true, null, null),
        };
        var obj = new JsonObject { ["API_KEY"] = JsonValue.Create("secret") };

        var sensitiveSet = SensitiveSet(schema);
        PluginDiagnosticsService.RedactInPlace(obj, sensitiveSet);

        obj["API_KEY"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
    }

    [Fact]
    public void RedactConfig_leaves_nonpresent_schema_keys_unredacted()
    {
        var schema = new[]
        {
            new PluginConfigField("api_key", "API Key", PluginConfigFieldType.Text, true, true, null, null),
        };
        var config = new Dictionary<string, string>
        {
            ["api_key"] = "secret-123",
            ["unlisted_field"] = "unlisted-value",
        };

        var redacted = PluginDiagnosticsService.RedactConfig(config, schema, null, new HashSet<string>());

        redacted["api_key"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        redacted["unlisted_field"]!.GetValue<string>().Should().Be("unlisted-value");
    }

    [Fact]
    public void RedactConfig_parses_nested_json_in_string_values()
    {
        var schema = new[]
        {
            new PluginConfigField("token", "Token", PluginConfigFieldType.Text, true, true, null, null),
        };
        var config = new Dictionary<string, string>
        {
            ["settings"] = """{"token": "secret-abc", "name": "example"}""",
        };

        var redacted = PluginDiagnosticsService.RedactConfig(config, schema, null, new HashSet<string>());

        var settingsObj = redacted["settings"]!.AsObject();
        settingsObj["token"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        settingsObj["name"]!.GetValue<string>().Should().Be("example");
    }

    [Fact]
    public void RedactConfig_handles_array_of_objects_in_string_value()
    {
        var schema = new[]
        {
            new PluginConfigField("key", "Key", PluginConfigFieldType.Text, true, true, null, null),
        };
        var config = new Dictionary<string, string>
        {
            ["items"] = """[{"key": "secret-1", "id": 1}, {"key": "secret-2", "id": 2}]""",
        };

        var redacted = PluginDiagnosticsService.RedactConfig(config, schema, null, new HashSet<string>());

        var arr = redacted["items"]!.AsArray();
        arr.Count.Should().Be(2);
        arr[0]!.AsObject()["key"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        arr[1]!.AsObject()["key"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
    }

    [Fact]
    public void RedactConfig_empty_schema_returns_unredacted_config()
    {
        var config = new Dictionary<string, string>
        {
            ["any_key"] = "any_value",
        };

        var redacted = PluginDiagnosticsService.RedactConfig(config, Array.Empty<PluginConfigField>(), null, new HashSet<string>());

        redacted.Should().ContainKey("any_key");
        redacted["any_key"]!.GetValue<string>().Should().Be("any_value");
    }

    [Fact]
    public void RedactInPlace_handles_null_values_gracefully()
    {
        var schema = new[]
        {
            new PluginConfigField("nullable_secret", "Nullable Secret", PluginConfigFieldType.Text, false, true, null, null),
        };
        var obj = new JsonObject { ["nullable_secret"] = null };

        var sensitiveSet = SensitiveSet(schema);
        PluginDiagnosticsService.RedactInPlace(obj, sensitiveSet);

        obj["nullable_secret"]!.GetValue<string>().Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
    }

    [Fact]
    public void RedactInPlace_deep_nesting_three_levels()
    {
        var schema = new[]
        {
            new PluginConfigField("secret", "Secret", PluginConfigFieldType.Text, true, true, null, null),
        };
        var obj = new JsonObject
        {
            ["level1"] = new JsonObject
            {
                ["level2"] = new JsonObject
                {
                    ["level3"] = new JsonObject
                    {
                        ["secret"] = JsonValue.Create("deep-secret"),
                        ["public"] = JsonValue.Create("visible"),
                    },
                },
            },
        };

        var sensitiveSet = SensitiveSet(schema);
        PluginDiagnosticsService.RedactInPlace(obj, sensitiveSet);

        var deepSecret = obj["level1"]!.AsObject()["level2"]!.AsObject()["level3"]!.AsObject()["secret"]!.GetValue<string>();
        deepSecret.Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        var deepPublic = obj["level1"]!.AsObject()["level2"]!.AsObject()["level3"]!.AsObject()["public"]!.GetValue<string>();
        deepPublic.Should().Be("visible");
    }

    [Fact]
    public void PluginDiagnosticsPayload_contains_all_required_top_level_keys()
    {
        var payload = new PluginDiagnosticsPayload(
            PluginTypeId: "test-plugin",
            DisplayName: "Test Plugin",
            Version: "1.0.0",
            AssemblyPath: "/path/to/assembly.dll",
            InstanceId: Guid.NewGuid(),
            CreatedAtUtc: DateTimeOffset.UtcNow,
            LastStartedAtUtc: DateTimeOffset.UtcNow.AddHours(-1),
            RestartCount: 2,
            CurrentHealth: "healthy",
            FaultedReason: null,
            ConfigRedacted: new Dictionary<string, JsonNode?> { ["key"] = JsonValue.Create("value") },
            LastAuditEntries: Array.Empty<PluginDiagnosticsAuditEntry>(),
            LastDeviceEvents: Array.Empty<PluginDiagnosticsDeviceEvent>(),
            PluginCustomData: null,
            View: null,
            ReplicaId: "replica-a");

        payload.PluginTypeId.Should().Be("test-plugin");
        payload.DisplayName.Should().Be("Test Plugin");
        payload.Version.Should().Be("1.0.0");
        payload.AssemblyPath.Should().Be("/path/to/assembly.dll");
        payload.CreatedAtUtc.Should().NotBe(default);
        payload.LastStartedAtUtc.Should().NotBeNull();
        payload.RestartCount.Should().Be(2);
        payload.CurrentHealth.Should().Be("healthy");
        payload.FaultedReason.Should().BeNull();
        payload.ConfigRedacted.Should().ContainKey("key");
        payload.LastAuditEntries.Should().BeEmpty();
        payload.LastDeviceEvents.Should().BeEmpty();
    }

    [Fact]
    public void PluginDiagnosticsAuditEntry_contains_required_fields()
    {
        var entry = new PluginDiagnosticsAuditEntry(
            TimestampUtc: DateTimeOffset.UtcNow,
            EventType: "test.event",
            UserId: Guid.NewGuid(),
            Description: "Test event",
            Details: null);

        entry.TimestampUtc.Should().NotBe(default);
        entry.EventType.Should().Be("test.event");
        entry.UserId.Should().NotBe(Guid.Empty);
        entry.Description.Should().Be("Test event");
        entry.Details.Should().BeNull();
    }

    [Fact]
    public void PluginDiagnosticsDeviceEvent_contains_required_fields()
    {
        var evt = new PluginDiagnosticsDeviceEvent(
            TimestampUtc: DateTimeOffset.UtcNow,
            LogicalDeviceId: Guid.NewGuid(),
            StateProperty: "power",
            PreviousValue: "on",
            NewValue: "off",
            EventSource: "plugin");

        evt.TimestampUtc.Should().NotBe(default);
        evt.LogicalDeviceId.Should().NotBe(Guid.Empty);
        evt.StateProperty.Should().Be("power");
        evt.PreviousValue.Should().Be("on");
        evt.NewValue.Should().Be("off");
        evt.EventSource.Should().Be("plugin");
    }
    private static HashSet<string> SensitiveSet(IReadOnlyCollection<PluginConfigField> schema) =>
        schema.Where(field => field.Sensitive).Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
