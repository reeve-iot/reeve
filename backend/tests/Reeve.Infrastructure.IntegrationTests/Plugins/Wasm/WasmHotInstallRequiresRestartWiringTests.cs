using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmHotInstallRequiresRestartWiringTests
{
    public WasmHotInstallRequiresRestartWiringTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static (byte[] Bytes, string Sha) MinimalModule()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        return (bytes, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
    }

    [Fact]
    public async Task A_declined_hot_register_that_repeats_on_boot_is_reported_rejected_with_the_reason()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedPermissions: ["http.outbound", "devices.control"])));

        var (bytes, sha) = MinimalModule();
        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(A_declined_hot_register_that_repeats_on_boot_is_reported_rejected_with_the_reason),
            bytes, runtimeOverride: runtime);
        var (repoId, version) = await harness.SeedWasmReleaseAsync("reeve.example.declined", "plugin.wasm", sha);
        var instanceId = await harness.SeedInstanceAsync("reeve.example.declined", "Declined");

        var response = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Declined", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        response.RequiresRestart.Should().BeFalse("a restart re-runs the same echo check and refuses again");
        response.ArtifactRejectedReason.Should().NotBeNullOrWhiteSpace();
        harness.Manager.GetArtifactRejected(instanceId).Should().NotBeNullOrWhiteSpace(
            "the install hook MUST write the Rejected badge on the resolved instance so the operator sees why");
        harness.Manager.GetRequiresRestart(instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_module_that_traps_on_load_is_reported_rejected()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>())
            .Returns<IWasmModule>(_ => throw new WasmInvocationException("forced load failure"));

        var (bytes, sha) = MinimalModule();
        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(A_module_that_traps_on_load_is_reported_rejected),
            bytes, runtimeOverride: runtime);
        var (repoId, version) = await harness.SeedWasmReleaseAsync("reeve.example.throwing", "plugin.wasm", sha);
        var instanceId = await harness.SeedInstanceAsync("reeve.example.throwing", "Throwing");

        var response = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Throwing", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        response.RequiresRestart.Should().BeFalse("a module that traps on every load is refused again on the next boot");
        response.ArtifactRejectedReason.Should().NotBeNullOrWhiteSpace();
        harness.Manager.GetArtifactRejected(instanceId).Should().NotBeNullOrWhiteSpace(
            "a refused artifact must reach the operator as the Rejected badge");
        harness.Manager.GetRequiresRestart(instanceId).Should().BeNull();
    }
}
