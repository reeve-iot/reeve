using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmHotInstallBlockTests
{
    public WasmHotInstallBlockTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.workflow-block-hello";
    private const string BlockTypeId = "hello";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "workflow-block-hello.wasm"));

    [Fact]
    public async Task Installing_a_block_registers_it_in_the_live_registry_without_restart()
    {
        File.Exists(FixturePath).Should().BeTrue();
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();

        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_a_block_registers_it_in_the_live_registry_without_restart), wasmBytes);

        harness.BlockRegistry.Find(BlockTypeId).Should().BeNull("the registry must be empty before install");

        var (repoId, version) = await harness.SeedWasmReleaseAsync(PluginTypeId, "workflow-block-hello.wasm", sha);

        var response = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Hello Block", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }),
            cancellationToken: CancellationToken.None);

        response.RequiresRestart.Should().BeFalse();
        harness.BlockRegistry.Find(BlockTypeId)
            .Should().NotBeNull("the workflow block must be hot-registered into the live WorkflowBlockRegistry");

        harness.Dispose();
    }
}
