using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ClearExtensions;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Core;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class ExplicitAppendSettingsTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Moment = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Saving_the_oidc_settings_appends_oidc()
    {
        var entries = await world.CapturedByServicesAsync(sp =>
            sp.GetRequiredService<IntegrationSettingsStore>().SaveOidcAsync(OidcRequest(enabled: true, Guid.NewGuid()), Moment));

        entries.Should().Equal([("oidc", (string?)null)]);
    }

    [Fact]
    public async Task A_failed_oidc_append_leaves_the_previous_settings()
    {
        var provider = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            await seed.ServiceProvider.GetRequiredService<IntegrationSettingsStore>().SaveOidcAsync(OidcRequest(enabled: true, provider), Moment);
        }

        var failed = await world.AppendFailsAsync(sp =>
            sp.GetRequiredService<IntegrationSettingsStore>().SaveOidcAsync(OidcRequest(enabled: false, provider), Moment));

        failed.Should().BeTrue();
        (await world.ScalarAsync("""SELECT "ValueJson"->>'enabled' FROM integration.integration_settings WHERE "IntegrationKey" = 'oidc' AND "SettingKey" = 'settings'"""))
            .Should().Be("true");
    }

    [Fact]
    public async Task Updating_an_instance_appends_one_plugin_instance_entry_for_the_configuration_and_the_revision()
    {
        var revisionBefore = await RevisionAsync();

        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<PluginManagementService>().UpdateInstanceAsync(
            Guid.NewGuid(), world.PluginInstanceId,
            new UpdatePluginInstanceRequest("Renamed", null, new Dictionary<string, string> { ["host"] = "10.0.0.1" }),
            CancellationToken.None));

        entries.Should().Equal([("plugin_instance", world.PluginInstanceId.ToString())]);
        (await RevisionAsync()).Should().Be(revisionBefore + 1);
    }

    [Fact]
    public async Task Saving_the_media_plane_switches_appends_media_plane()
    {
        var entries = await world.CapturedByServicesAsync(_ =>
            world.Services.GetRequiredService<MediaPlaneSwitches>()
                .SaveAsync(new UpdateMediaPlaneSwitchesRequest(true, false, true), CancellationToken.None));

        entries.Should().Equal([("media_plane", (string?)null)]);
    }

    [Fact]
    public async Task A_failed_media_plane_append_leaves_the_switches_unsaved()
    {
        var failed = await world.AppendFailsAsync(_ =>
            world.Services.GetRequiredService<MediaPlaneSwitches>()
                .SaveAsync(new UpdateMediaPlaneSwitchesRequest(false, false, false), CancellationToken.None));

        failed.Should().BeTrue();
        (await world.ScalarAsync("""SELECT count(*) FROM integration.integration_settings WHERE "IntegrationKey" = 'mediaPlane' AND "ValueJson"->>'webRtc' = 'false'"""))
            .Should().Be(0L);
    }

    [Fact]
    public async Task The_orchestrator_settings_put_appends_workload_settings_once()
    {
        await world.ScalarAsync("DELETE FROM integration.workload_settings");
        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IWorkloadOrchestratorSettingsWriter>()
            .UpdateAsync(new WorkloadOrchestratorSettings()));

        entries.Should().Equal([("workload_settings", (string?)null)]);
    }

    [Fact]
    public async Task A_failed_orchestrator_put_append_leaves_the_settings_unsaved()
    {
        const string Marker = "put-append-failure-marker";
        var submitted = new WorkloadOrchestratorSettings
        {
            Providers = new Dictionary<WorkloadProviderId, System.Text.Json.JsonElement>
            {
                [WorkloadProviderId.Parse("put-append-probe")] = System.Text.Json.JsonDocument.Parse($$"""{"marker":"{{Marker}}"}""").RootElement,
            },
        };

        var failed = await world.AppendFailsAsync(sp => sp.GetRequiredService<IWorkloadOrchestratorSettingsWriter>().UpdateAsync(submitted));

        failed.Should().BeTrue();
        (await world.ScalarAsync($"""SELECT (SELECT count(*) FROM integration.integration_settings WHERE "ValueJson"::text LIKE '%{Marker}%') + (SELECT count(*) FROM integration.workload_settings WHERE document::text LIKE '%{Marker}%')""")).Should().Be(0L);
    }

    [Fact]
    public async Task The_provider_entry_put_appends_workload_settings_once()
    {
        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IWorkloadOrchestratorSettingsWriter>()
            .SaveProviderEntryAsync(
                Reeve.Workloads.Providers.Docker.DockerProvider.Id,
                System.Text.Json.JsonDocument.Parse("""{"gatewayUrl":"http://docker.example:8080"}""").RootElement));

        entries.Should().Equal([("workload_settings", (string?)null)]);
    }

    private async Task<long> RevisionAsync() =>
        (long)(await world.ScalarAsync($"""SELECT "ConfigRevision" FROM integration.plugin_instances WHERE "Id" = '{world.PluginInstanceId}'"""))!;

    private static UpdateOidcSettingsRequest OidcRequest(bool enabled, Guid provider) => new(enabled, false,
        [new OidcProviderConfigurationRequest(provider, "Test", "https://auth.example.com", null, "https://auth.example.com/auth",
            "https://auth.example.com/token", "client-id", "secret", "openid", "/callback", true, false, null)]);
}
