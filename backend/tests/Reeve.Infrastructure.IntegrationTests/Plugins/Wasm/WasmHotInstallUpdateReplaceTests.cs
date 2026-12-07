using System.Security.Cryptography;
using System.Collections.Generic;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using NSubstitute;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmHotInstallUpdateReplaceTests
{
    public WasmHotInstallUpdateReplaceTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.notification-webhook";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "notification-webhook.wasm"));

    [Fact]
    public async Task Updating_a_running_notification_sink_stops_the_prior_instance_and_runs_the_new_one()
    {
        var wasmBytes = await File.ReadAllBytesAsync(FixturePath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();

        var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Updating_a_running_notification_sink_stops_the_prior_instance_and_runs_the_new_one), wasmBytes);
        var (repoId, v1) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "notification-webhook.wasm", sha, version: "1.0.0",
            requestedCodes: new[] { PluginPermissions.HttpOutbound }, requestedHosts: new[] { "*" });
        var instanceId = await harness.SeedInstanceAsync(
            PluginTypeId, "Webhook",
            config: new Dictionary<string, string> { ["url"] = "https://hooks.reeve.test/notify" });

        await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(v1, "Webhook", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);
        var priorProxy = harness.Manager.GetOutputPlugin(instanceId);
        priorProxy.Should().NotBeNull();

        var (_, v2) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "notification-webhook.wasm", sha, version: "1.1.0", repoId: repoId,
            requestedCodes: new[] { PluginPermissions.HttpOutbound }, requestedHosts: new[] { "*" });
        var update = await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(v2, "Webhook", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        update.RequiresRestart.Should().BeFalse();

        var newProxy = harness.Manager.GetOutputPlugin(instanceId);
        newProxy.Should().NotBeNull("the new instance must be running without a restart");
        newProxy.Should().NotBeSameAs(priorProxy,
            "the prior running proxy must be STOPPED and REPLACED by one built on the new factory");
        harness.Manager.GetRunningInstanceIds(PluginTypeId).Should().HaveCount(1,
            "a factory-kind replace must never leave two instances of the type running side by side");

        await harness.Manager.StopAllAsync(CancellationToken.None);
        harness.Dispose();
    }

    [Fact]
    public async Task Updating_a_plugin_that_newly_marks_a_field_sensitive_encrypts_existing_values_before_activation()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var descriptors = new Queue<Reeve.PluginAbstractions.WasmPluginDescriptor>(
        [
            WasmDescriptorJson.Parse("""{"schemaVersion":"1.0.0","kind":"notification-sink","displayName":"X"}"""),
            WasmDescriptorJson.Parse("""{"schemaVersion":"1.0.0","kind":"notification-sink","displayName":"X","configSchema":[{"name":"WebhookUrl","type":"text","sensitive":true}]}""")
        ]);
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(Arg.Any<IWasmModule>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("{}"));
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(descriptors.Dequeue()));

        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Updating_a_plugin_that_newly_marks_a_field_sensitive_encrypts_existing_values_before_activation),
            bytes, runtimeOverride: runtime);
        var (repoId, v1) = await harness.SeedWasmReleaseAsync(
            PluginTypeId, "plugin.wasm", sha, "1.0.0", requestedCodes: []);
        var instanceId = await harness.SeedInstanceAsync(PluginTypeId, "Webhook", isEnabled: false,
            config: new Dictionary<string, string> { ["WebhookUrl"] = "https://old.example/hook" });

        await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(v1, "Webhook", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);
        var (_, v2) = await harness.SeedWasmReleaseAsync(PluginTypeId, "plugin.wasm", sha, "1.1.0", repoId,
            requestedCodes: []);
        await harness.RepositoryService.InstallAsync(
            harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(v2, "Webhook", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            cancellationToken: CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        (await harness.Db.PluginInstances.AsNoTracking().Where(instance => instance.Id == instanceId)
            .Select(instance => instance.IsEnabled).SingleAsync()).Should().BeFalse();
        var row = await harness.Db.IntegrationSettings.AsNoTracking()
            .SingleAsync(setting => setting.IntegrationKey == instanceId.ToString("N"));
        row.ValueJson.Should().NotContain("https://old.example/hook");
        var settings = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(harness.Db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        (await settings.GetInstanceConfigAsync(instanceId))["WebhookUrl"].Should().Be("https://old.example/hook");
    }

    [Fact]
    public async Task A_failed_instance_migration_skips_create_and_recovery_retries_before_create()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var descriptor = WasmDescriptorJson.Parse("""{"schemaVersion":"1.0.0","kind":"notification-sink","displayName":"X","configSchema":[{"name":"WebhookUrl","type":"text","sensitive":true}]}""");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(Arg.Any<IWasmModule>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("{}"));
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(descriptor));

        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(A_failed_instance_migration_skips_create_and_recovery_retries_before_create), bytes, runtimeOverride: runtime);
        var (repoId, version) = await harness.SeedWasmReleaseAsync(PluginTypeId, "plugin.wasm", sha, "1.0.0", requestedCodes: []);
        var instanceId = await harness.SeedInstanceAsync(PluginTypeId, "Webhook", isEnabled: true,
            config: new Dictionary<string, string> { ["WebhookUrl"] = "retry-secret" });
        var settingsRow = await harness.Db.IntegrationSettings.SingleAsync(row => row.IntegrationKey == instanceId.ToString("N"));
        settingsRow.UpdateValue("""{"WebhookUrl":42}""", DateTimeOffset.UtcNow);
        await harness.Db.SaveChangesAsync();

        await harness.RepositoryService.InstallAsync(harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Webhook", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId), cancellationToken: CancellationToken.None);

        harness.Manager.IsInstanceRunning(instanceId).Should().BeFalse("malformed persisted settings must stop before factory Create");
        harness.Manager.GetHealth(instanceId).Status.Should().Be(PluginHealthStatus.Faulted);
        harness.Manager.GetHealth(instanceId).Message.Should().NotContain("retry-secret");
        runtime.Received(1).LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());

        settingsRow.UpdateValue("""{"WebhookUrl":"retry-secret"}""", DateTimeOffset.UtcNow);
        await harness.Db.SaveChangesAsync();
        (await harness.Manager.RecoverEnabledInstancesAsync(CancellationToken.None)).Should().Be(1);
        await harness.Manager.SettledAsync(instanceId);

        harness.Manager.IsInstanceRunning(instanceId).Should().BeTrue();
        runtime.Received(2).LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());
        harness.Db.ChangeTracker.Clear();
        var stored = await harness.Db.IntegrationSettings.AsNoTracking()
            .SingleAsync(row => row.IntegrationKey == instanceId.ToString("N"));
        stored.ValueJson.Should().NotContain("retry-secret");
        var reader = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            harness.Db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        (await reader.GetInstanceConfigAsync(instanceId))["WebhookUrl"].Should().Be("retry-secret");
    }

    [Fact]
    public async Task A_protection_failure_in_the_instance_migration_skips_create()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var descriptor = WasmDescriptorJson.Parse("""{"schemaVersion":"1.0.0","kind":"notification-sink","displayName":"X","configSchema":[{"name":"WebhookUrl","type":"text","sensitive":true}]}""");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(Arg.Any<IWasmModule>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("{}"));
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(descriptor));

        var options = new WasmHotInstallHarnessOptions(
            MigrationDataProtectionProvider: new FailingProtectDataProtectionProvider(TestDbContextFactory.DataProtectionProvider));
        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(A_protection_failure_in_the_instance_migration_skips_create), bytes, runtime, options);
        var (repoId, version) = await harness.SeedWasmReleaseAsync(PluginTypeId, "plugin.wasm", sha, requestedCodes: []);
        var instanceId = await harness.SeedInstanceAsync(PluginTypeId, "Webhook", isEnabled: true,
            config: new Dictionary<string, string> { ["WebhookUrl"] = "must-remain-plaintext-in-db" });

        await harness.RepositoryService.InstallAsync(harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Webhook", IsEnabled: true,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId), cancellationToken: CancellationToken.None);

        harness.Manager.IsInstanceRunning(instanceId).Should().BeFalse();
        harness.Manager.GetHealth(instanceId).Status.Should().Be(PluginHealthStatus.Faulted);
        harness.Manager.GetHealth(instanceId).Message.Should().NotContain("must-remain-plaintext-in-db");
        runtime.Received(1).LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());
    }

    [Fact]
    public async Task Boot_migrates_a_disabled_instance_without_starting_it()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var descriptor = WasmDescriptorJson.Parse("""{"schemaVersion":"1.0.0","kind":"notification-sink","displayName":"X","configSchema":[{"name":"WebhookUrl","type":"text","sensitive":true}]}""");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(Arg.Any<IWasmModule>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("{}"));
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(descriptor));

        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(Boot_migrates_a_disabled_instance_without_starting_it), bytes, runtime);
        var (repoId, version) = await harness.SeedWasmReleaseAsync(PluginTypeId, "plugin.wasm", sha, requestedCodes: []);
        await harness.RepositoryService.InstallAsync(harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Webhook", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }), cancellationToken: CancellationToken.None);
        var instanceId = await harness.SeedInstanceAsync(PluginTypeId, "Webhook", isEnabled: false,
            config: new Dictionary<string, string> { ["WebhookUrl"] = "boot-disabled-secret" });

        await harness.BootActivator.ActivateAsync(CancellationToken.None);

        (await harness.Db.PluginInstances.AsNoTracking().Where(row => row.Id == instanceId)
            .Select(row => row.IsEnabled).SingleAsync()).Should().BeFalse();
        var row = await harness.Db.IntegrationSettings.AsNoTracking()
            .SingleAsync(item => item.IntegrationKey == instanceId.ToString("N"));
        row.ValueJson.Should().NotContain("boot-disabled-secret");
        var reader = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            harness.Db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        (await reader.GetInstanceConfigAsync(instanceId))["WebhookUrl"].Should().Be("boot-disabled-secret");
        await runtime.DidNotReceive().CallAsync(Arg.Any<IWasmModule>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_cold_start_migrates_a_sensitive_field_before_the_factory_creates_the_instance()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var descriptor = WasmDescriptorJson.Parse("""{"schemaVersion":"1.0.0","kind":"notification-sink","displayName":"X","configSchema":[{"name":"WebhookUrl","type":"text","sensitive":true}]}""");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(Arg.Any<IWasmModule>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("{}"));
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(descriptor));

        using var harness = await WasmHotInstallHarness.CreateAsync(
            nameof(A_cold_start_migrates_a_sensitive_field_before_the_factory_creates_the_instance), bytes, runtimeOverride: runtime);
        var (repoId, version) = await harness.SeedWasmReleaseAsync(PluginTypeId, "plugin.wasm", sha, "1.0.0", requestedCodes: []);
        var instanceId = await harness.SeedInstanceAsync(PluginTypeId, "Webhook", isEnabled: false,
            config: new Dictionary<string, string> { ["WebhookUrl"] = "cold-start-secret" });
        await harness.RepositoryService.InstallAsync(harness.AdminUserId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Webhook", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId), cancellationToken: CancellationToken.None);

        await harness.BootActivator.ActivateAsync(CancellationToken.None);
        var instance = await harness.Db.PluginInstances.SingleAsync(row => row.Id == instanceId);
        instance.SetEnabled(true, DateTimeOffset.UtcNow);
        await harness.Db.SaveChangesAsync();
        await harness.Manager.StartInstanceAsync(instanceId, CancellationToken.None);

        harness.Manager.IsInstanceRunning(instanceId).Should().BeTrue();
        harness.Db.ChangeTracker.Clear();
        var row = await harness.Db.IntegrationSettings.AsNoTracking().SingleAsync(item => item.IntegrationKey == instanceId.ToString("N"));
        row.ValueJson.Should().NotContain("cold-start-secret");
        var reader = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            harness.Db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        (await reader.GetInstanceConfigAsync(instanceId))["WebhookUrl"].Should().Be("cold-start-secret");
    }

    private sealed class FailingProtectDataProtectionProvider(IDataProtectionProvider inner) : IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose) => new FailingProtector(inner.CreateProtector(purpose));
    }

    private sealed class FailingProtector(IDataProtector inner) : IDataProtector
    {
        public byte[] Protect(byte[] plaintext) => throw new InvalidOperationException("protection unavailable");

        public byte[] Unprotect(byte[] protectedData) => inner.Unprotect(protectedData);

        public IDataProtector CreateProtector(string purpose) => new FailingProtector(inner.CreateProtector(purpose));
    }
}
