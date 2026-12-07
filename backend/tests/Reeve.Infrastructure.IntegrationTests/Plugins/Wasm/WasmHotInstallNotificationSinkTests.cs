using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmHotInstallNotificationSinkTests
{
    public WasmHotInstallNotificationSinkTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.notification-webhook";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "notification-webhook.wasm"));

    [Fact]
    public async Task Installing_an_enabled_notification_sink_makes_it_running_without_restart()
    {
        File.Exists(FixturePath).Should().BeTrue();
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();

        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_an_enabled_notification_sink_makes_it_running_without_restart), wasmBytes);

        var (repoId, version) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "notification-webhook.wasm", sha,
            requestedCodes: new[] { PluginPermissions.HttpOutbound }, requestedHosts: new[] { "*" });
        var instanceId = await harness.SeedInstanceAsync(
            PluginTypeId, "Hot Webhook",
            config: new Dictionary<string, string> { ["url"] = "https://hooks.reeve.test/notify" });

        var response = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Hot Webhook", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        response.RequiresRestart.Should().BeFalse("the notification sink must hot-register");

        harness.Manager.GetOutputPlugin(instanceId)
            .Should().NotBeNull("the WASM notification sink must be running the instant install returns");

        await harness.Manager.StopAllAsync(CancellationToken.None);
        harness.Dispose();
    }

    [Fact]
    public async Task Installing_starts_an_enabled_instance_whose_type_id_differs_only_by_case()
    {
        File.Exists(FixturePath).Should().BeTrue();
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();

        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_starts_an_enabled_instance_whose_type_id_differs_only_by_case), wasmBytes);

        var (repoId, version) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "notification-webhook.wasm", sha,
            requestedCodes: new[] { PluginPermissions.HttpOutbound }, requestedHosts: new[] { "*" });
        var instanceId = await harness.SeedInstanceAsync(
            PluginTypeId.ToUpperInvariant(), "Hot Webhook",
            config: new Dictionary<string, string> { ["url"] = "https://hooks.reeve.test/notify" });

        await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Hot Webhook", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        harness.Manager.GetOutputPlugin(instanceId)
            .Should().NotBeNull("the registry resolves this instance's factory case-insensitively, so activation must find it too");

        await harness.Manager.StopAllAsync(CancellationToken.None);
        harness.Dispose();
    }
}
