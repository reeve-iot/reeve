using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class AdditionalEntityTests
{
    [Fact]
    public void RefreshToken_tracks_active_state_and_revocation()
    {
        var now = DateTimeOffset.UtcNow;
        var refreshToken = new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "token-hash", now, now.AddMinutes(5));

        refreshToken.IsActiveAt(now.AddMinutes(1)).Should().BeTrue();
        refreshToken.Revoke(now.AddMinutes(2), " rotated ", Guid.NewGuid());

        refreshToken.IsActiveAt(now.AddMinutes(3)).Should().BeFalse();
        refreshToken.RevocationReason.Should().Be("rotated");
        refreshToken.ReplacedByTokenId.Should().NotBeNull();
    }

    [Fact]
    public void IntegrationStatus_update_normalizes_optional_values()
    {
        var status = new IntegrationStatus(Guid.NewGuid(), IntegrationKind.Oidc, IntegrationHealthStatus.Unknown, null, null);
        var syncedAt = DateTimeOffset.UtcNow;

        status.Update(IntegrationHealthStatus.Healthy, syncedAt, " healthy ");

        status.HealthStatus.Should().Be(IntegrationHealthStatus.Healthy);
        status.Message.Should().Be("healthy");
    }

    [Fact]
    public void DeviceCloudExposure_update_transfers_ownership_to_new_plugin_instance()
    {
        var deviceId = Guid.NewGuid();
        var originalInstanceId = Guid.NewGuid();
        var newInstanceId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;
        var metadata = new DeviceCloudExposure(deviceId, originalInstanceId, JsonDocument.Parse("{\"sourceId\":\"x\"}"), createdAt);

        var updatedAt = createdAt.AddMinutes(5);
        metadata.Update(newInstanceId, JsonDocument.Parse("{\"isExposed\":true}"), updatedAt);

        metadata.PluginInstanceId.Should().Be(newInstanceId);
        metadata.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void Telemetry_bounds_an_over_long_text_value_to_the_column()
    {
        var reported = new string('z', TelemetrySample.MaxTextValueLength + 1);
        var sample = new TelemetrySample(
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "status", null, "  " + reported + "  ", null, null, "normal");

        sample.TextValue.Should().Be(reported[..TelemetrySample.MaxTextValueLength]);
    }

    [Fact]
    public void Telemetry_and_events_normalize_fields()
    {
        var telemetry = new TelemetrySample(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, " temperature ", 21.5d, " warm ", true, " c ", " good ");
        var stateEvent = new DeviceStateEvent(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, " state ", " off ", " on ", " mqtt ");
        var integrationEvent = new IntegrationEventLog(Guid.NewGuid(), IntegrationKind.Oidc, DateTimeOffset.UtcNow, " warning ", " bridge.offline ", " payload ");
        var auditEntry = new AuditEntry(Guid.NewGuid(), Guid.NewGuid(), " auth.login ", " auth ", " ok ", " { } ", DateTimeOffset.UtcNow);
        var externalIdentity = new ExternalIdentityLink(Guid.NewGuid(), Guid.NewGuid(), " https://issuer ", " subject ", " provider ", DateTimeOffset.UtcNow);

        telemetry.MetricName.Should().Be("temperature");
        telemetry.TextValue.Should().Be("warm");
        telemetry.Unit.Should().Be("c");
        telemetry.Quality.Should().Be("good");
        stateEvent.StateProperty.Should().Be("state");
        stateEvent.PreviousValue.Should().Be("off");
        stateEvent.NewValue.Should().Be("on");
        stateEvent.EventSource.Should().Be("mqtt");
        integrationEvent.Severity.Should().Be("warning");
        integrationEvent.EventCode.Should().Be("bridge.offline");
        integrationEvent.PayloadSummary.Should().Be("payload");
        auditEntry.EventType.Should().Be("auth.login");
        auditEntry.Scope.Should().Be("auth");
        auditEntry.Description.Should().Be("ok");
        auditEntry.MetadataJson.Should().Be("{ }");
        externalIdentity.Issuer.Should().Be("https://issuer");
        externalIdentity.Subject.Should().Be("subject");
        externalIdentity.ProviderName.Should().Be("provider");
    }

    [Fact]
    public void DeviceCapability_set_friendly_name_and_update_metadata()
    {
        var deviceId = Guid.NewGuid();
        var capability = new DeviceCapability(Guid.NewGuid(), deviceId, "state_l1", "State", true, null);

        capability.SetFriendlyName(" Main Light ");
        capability.UpdateMetadata(" New State ", false, " % ", "[\"ON\", \"OFF\"]");

        capability.FriendlyName.Should().Be("Main Light");
        capability.DisplayName.Should().Be("New State");
        capability.IsControllable.Should().BeFalse();
        capability.Unit.Should().Be("%");
        capability.AllowedValuesJson.Should().Be("[\"ON\", \"OFF\"]");

        capability.SetFriendlyName(null);
        capability.FriendlyName.Should().BeNull();
    }
}
