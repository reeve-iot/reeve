using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmBootSelfHealTests
{
    public WasmBootSelfHealTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.workflow-block-hello";
    private const string ManifestFileName = "reeve-plugin.json";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "workflow-block-hello.wasm"));

    [Fact]
    public async Task Install_stamps_the_installed_version_and_boot_reconcile_re_pulls_wiped_artifacts()
    {
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();

        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Install_stamps_the_installed_version_and_boot_reconcile_re_pulls_wiped_artifacts), wasmBytes);

        var (repoId, version) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "workflow-block-hello.wasm", sha, version: "1.4.2");

        await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Hello Block", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }),
            cancellationToken: CancellationToken.None);

        var grant = await harness.Db.PluginGrants.AsNoTracking()
            .SingleAsync(g => g.RepositoryId == repoId && g.PluginTypeId == PluginTypeId);
        grant.InstalledVersion.Should().Be("1.4.2");

        var installDir = Path.Combine(harness.CustomDir, repoId.ToString("D"), version);
        File.Exists(Path.Combine(installDir, ManifestFileName)).Should().BeTrue("install wrote the artifact");
        Directory.Delete(Path.Combine(harness.CustomDir, repoId.ToString("D")), recursive: true);
        File.Exists(Path.Combine(installDir, ManifestFileName)).Should().BeFalse("the replica booted with empty storage");

        var reconciler = new PluginArtifactBootReconciler(
            harness.ScopeFactory, harness.RepositoryService, NullLogger<PluginArtifactBootReconciler>.Instance);

        var restored = await reconciler.ReconcileAsync(CancellationToken.None);

        restored.Should().Be(1);
        File.Exists(Path.Combine(installDir, ManifestFileName))
            .Should().BeTrue("the boot reconciler re-materialized the wiped artifact from its source");
    }
}
