using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmHotInstallFactoryKindsTests
{
    public WasmHotInstallFactoryKindsTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static (byte[] Bytes, string Sha) MinimalModule()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        return (bytes, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static IWasmRuntime RuntimeReporting(string kind)
    {
        var rt = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        rt.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        rt.DescribeAsync(module, Arg.Any<CancellationToken>())
            .Returns(WasmDescriptorJson.Parse($"{{\"schemaVersion\":\"1.0.0\",\"kind\":\"{kind}\",\"displayName\":\"X\"}}"));
        return rt;
    }

    [Theory]
    [InlineData("mqtt-subscribe", "reeve.example.mqtt-sub")]
    [InlineData("device-driver", "reeve.example.driver")]
    public async Task Installing_an_enabled_mqtt_or_driver_starts_it_without_restart(string kind, string typeId)
    {
        var (bytes, sha) = MinimalModule();
        var harness = await WasmHotInstallHarness.CreateAsync(
            $"{nameof(Installing_an_enabled_mqtt_or_driver_starts_it_without_restart)}_{kind}",
            bytes, runtimeOverride: RuntimeReporting(kind));
        var (repoId, version) = await harness.SeedWasmReleaseAsync(
            typeId, "plugin.wasm", sha, requestedCodes: new[] { PluginPermissions.MqttOutbound },
            requestedHosts: new[] { "broker.local" });
        var instanceId = await harness.SeedInstanceAsync(
            typeId, "X", config: new Dictionary<string, string> { ["Host"] = "broker.local" });

        var response = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "X", IsEnabled: true,
                GrantedPermissions: new[] { PluginPermissions.MqttOutbound },
                GrantedHosts: new[] { "broker.local" },
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            CancellationToken.None);

        response.RequiresRestart.Should().BeFalse(
            "an mqtt/driver install with the mqtt grant must hot-start without a restart");
        harness.Manager.GetInputPlugin(instanceId)
            .Should().NotBeNull("the ingest/driver plugin must be running the instant install returns");

        await harness.Manager.StopAllAsync(CancellationToken.None);
        harness.Dispose();
    }

    [Fact]
    public async Task Installing_a_reserved_plugin_type_id_is_rejected()
    {
        var (bytes, sha) = MinimalModule();
        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_a_reserved_plugin_type_id_is_rejected),
            bytes, runtimeOverride: RuntimeReporting("notification-sink"));
        var (repoId, version) = await harness.SeedWasmReleaseAsync("marketplace", "plugin.wasm", sha);

        var act = async () => await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Bad", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }),
            CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be("reserved_plugin_type_id");

        harness.Dispose();
    }

    [Fact]
    public async Task Installing_a_padded_plugin_type_id_is_rejected()
    {
        var (bytes, sha) = MinimalModule();
        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_a_padded_plugin_type_id_is_rejected),
            bytes, runtimeOverride: RuntimeReporting("notification-sink"));
        var (repoId, version) = await harness.SeedWasmReleaseAsync("  acme.padded  ", "plugin.wasm", sha);

        var act = async () => await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Padded", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }),
            CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        thrown.Reason.Should().Be("padded_plugin_type_id",
            "the refusal must be its own reason, not folded into the reserved-route or generic manifest faults");
        thrown.Message.Should().Contain("whitespace", "the author has to be told what to strip");

        harness.Db.PluginInstances.Any(i => i.PluginTypeId == "acme.padded")
            .Should().BeFalse("nothing may be filed under the trimmed identity the publisher never declared");

        harness.Dispose();
    }

    [Fact]
    public async Task Installing_a_plugin_type_id_containing_a_slash_is_rejected()
    {
        var (bytes, sha) = MinimalModule();
        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Installing_a_plugin_type_id_containing_a_slash_is_rejected),
            bytes, runtimeOverride: RuntimeReporting("notification-sink"));
        var (repoId, version) = await harness.SeedWasmReleaseAsync("acme/coordinator", "plugin.wasm", sha);

        var act = async () => await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Slashed", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }),
            CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        thrown.Reason.Should().Be("unroutable_plugin_type_id",
            "the refusal needs its own reason, not the reserved-route one — nothing is being shadowed here");
        thrown.Message.Should().Contain("single path segment", "the author has to be told what the limit is");

        harness.Db.PluginInstances.Any(i => i.PluginTypeId == "acme/coordinator")
            .Should().BeFalse("a refused install may not leave the unaddressable type behind");

        harness.Dispose();
    }
}
