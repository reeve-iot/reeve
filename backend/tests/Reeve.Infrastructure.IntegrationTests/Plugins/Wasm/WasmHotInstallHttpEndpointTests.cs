using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmHotInstallHttpEndpointTests
{
    public WasmHotInstallHttpEndpointTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.http-endpoint-echo";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "http-endpoint-echo.wasm"));

    [Fact]
    public async Task Installing_an_enabled_http_endpoint_makes_it_resolvable_without_restart()
    {
        File.Exists(FixturePath).Should().BeTrue();
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();

        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_an_enabled_http_endpoint_makes_it_resolvable_without_restart), wasmBytes);
        var (repoId, version) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "http-endpoint-echo.wasm", sha,
            requestedCodes: new[] { PluginPermissions.HttpEndpoints });
        var instanceId = await harness.SeedInstanceAsync(PluginTypeId, "Echo");

        var response = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Echo", IsEnabled: true,
                GrantedPermissions: new[] { PluginPermissions.HttpEndpoints },
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        response.RequiresRestart.Should().BeFalse();
        harness.Manager.GetRunningEndpointPlugin(PluginTypeId)
            .Should().NotBeNull("a granted+running endpoint plugin must be reachable via the catch-all the instant install returns");

        await harness.Manager.StopAllAsync(CancellationToken.None);
        harness.Dispose();
    }
}
