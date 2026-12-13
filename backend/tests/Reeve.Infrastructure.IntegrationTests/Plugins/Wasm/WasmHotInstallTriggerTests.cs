using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmHotInstallTriggerTests
{
    public WasmHotInstallTriggerTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.trigger";

    private static IWasmRuntime TriggerRuntime()
    {
        var rt = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        rt.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        rt.DescribeAsync(module, Arg.Any<CancellationToken>())
            .Returns(WasmDescriptorJson.Parse("{\"schemaVersion\":\"1.0.0\",\"kind\":\"trigger\",\"displayName\":\"T\"}"));
        return rt;
    }

    [Fact]
    public async Task Installing_a_trigger_registers_the_type_and_signals_sync_then_update_requests_type_restart()
    {
        var wasmBytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(wasmBytes)).ToLowerInvariant();

        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_a_trigger_registers_the_type_and_signals_sync_then_update_requests_type_restart),
            wasmBytes, runtimeOverride: TriggerRuntime());
        var (repoId, v1) = await harness.SeedWasmReleaseAsync(PluginTypeId, "trigger.wasm", sha, version: "1.0.0");
        using var syncRequests = harness.Reloader.SubscribeSyncRequests();

        var install = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(v1, "Trig", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }),
            cancellationToken: CancellationToken.None);

        install.RequiresRestart.Should().BeFalse();
        harness.TriggerRegistry.Find(PluginTypeId)
            .Should().NotBeNull("the trigger TYPE must be hot-registered into the live TriggerPluginRegistry");
        syncRequests.TryTake().Should().BeTrue("install must signal the trigger sync loop");

        var (_, v2) = await harness.SeedWasmReleaseAsync(PluginTypeId, "trigger.wasm", sha, version: "1.1.0", repoId: repoId);
        while (syncRequests.TryTake()) { }

        var update = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(v2, "Trig", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }),
            cancellationToken: CancellationToken.None);

        update.RequiresRestart.Should().BeFalse();
        harness.Reloader.DrainTypeRestarts(_ => true).Should().Contain(PluginTypeId,
            "an update must force-restart the prior running trigger proxy of the type");

        harness.Dispose();
    }
}
