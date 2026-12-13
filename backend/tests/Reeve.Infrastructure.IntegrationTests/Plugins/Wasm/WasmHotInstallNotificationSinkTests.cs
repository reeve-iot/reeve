using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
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
    public async Task A_wasm_install_with_pools_and_no_default_ignores_the_pool_choice_and_writes_no_placement()
    {
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();
        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(A_wasm_install_with_pools_and_no_default_ignores_the_pool_choice_and_writes_no_placement), wasmBytes);
        await harness.Db.PluginPools.Where(pool => pool.IsDefault)
            .ExecuteUpdateAsync(set => set.SetProperty(pool => pool.IsDefault, false), CancellationToken.None);
        var (repoId, version) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "notification-webhook.wasm", sha,
            requestedCodes: new[] { PluginPermissions.HttpOutbound }, requestedHosts: new[] { "*" });
        var instanceId = await harness.SeedInstanceAsync(
            PluginTypeId, "No default",
            config: new Dictionary<string, string> { ["url"] = "https://hooks.reeve.test/notify" });

        var response = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "No default", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId, PoolId: "no-such-pool"),
            cancellationToken: CancellationToken.None);

        response.PluginTypeId.Should().Be(PluginTypeId);
        (await harness.Db.PluginPoolAssignments.AsNoTracking().CountAsync(assignment => assignment.PluginTypeId == PluginTypeId))
            .Should().Be(0);
        (await harness.Db.PluginInstallations.AsNoTracking().CountAsync(installation => installation.PluginTypeId == PluginTypeId))
            .Should().Be(1);

        await harness.Manager.StopAllAsync(CancellationToken.None);
        harness.Dispose();
    }

    [Fact]
    public async Task A_wasm_install_releases_a_placement_a_managed_declaration_wrote_for_the_type_and_audits_it()
    {
        File.Exists(FixturePath).Should().BeTrue();
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();
        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(A_wasm_install_releases_a_placement_a_managed_declaration_wrote_for_the_type_and_audits_it), wasmBytes);
        var poolId = await harness.Db.PluginPools.Where(pool => pool.IsDefault).Select(pool => pool.Id).SingleAsync(CancellationToken.None);
        harness.Db.PluginPoolAssignments.Add(new Reeve.Domain.Entities.PluginPoolAssignment(PluginTypeId, poolId, DateTimeOffset.UtcNow));
        await harness.Db.SaveChangesAsync(CancellationToken.None);
        var (repoId, version) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "notification-webhook.wasm", sha,
            requestedCodes: new[] { PluginPermissions.HttpOutbound }, requestedHosts: new[] { "*" });
        var instanceId = await harness.SeedInstanceAsync(
            PluginTypeId, "Placed",
            config: new Dictionary<string, string> { ["url"] = "https://hooks.reeve.test/notify" });

        await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Placed", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        (await harness.Db.PluginPoolAssignments.AsNoTracking().CountAsync(assignment => assignment.PluginTypeId == PluginTypeId))
            .Should().Be(0);
        (await harness.Db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == "plugin.pool.assigned"))
            .Should().Be(1);

        await harness.Manager.StopAllAsync(CancellationToken.None);
        harness.Dispose();
    }
}
