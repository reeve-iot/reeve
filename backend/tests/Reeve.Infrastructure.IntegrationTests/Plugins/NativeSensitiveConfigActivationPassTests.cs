using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class NativeSensitiveConfigActivationPassTests
{
    private const string PluginTypeId = "test.native-sensitive-pass";
    private const string FieldName = "WebhookUrl";
    private const string Secret = "https://secret.example/hook";

    [Fact]
    public async Task Native_boot_migrates_disabled_instance_settings_before_start_selection()
    {
        using var db = TestDbContextFactory.Create(nameof(Native_boot_migrates_disabled_instance_settings_before_start_selection));
        var instanceId = Guid.NewGuid();
        await SeedAsync(db, instanceId);
        var provider = ScopedMigrator(db);
        var root = Path.Combine(Path.GetTempPath(), "reeve-native-boot-pass-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var registry = Registry();
            var options = Options.Create(new PluginsOptions { PluginsDirectory = root });
            var registrar = Substitute.For<IWasmRegistrar>();
            var wasm = new WasmBootRegistrationActivator(registrar, registry, options,
                NullLogger<WasmBootRegistrationActivator>.Instance, provider.GetRequiredService<IServiceScopeFactory>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
            var instances = Substitute.For<IPluginInstanceManager>();
            var logger = NullLogger<PluginHostedService>.Instance;
            var startup = new PluginStartupState();
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var service = new PluginHostedService(instances, registry, wasm,
                new PluginArtifactBootReconciler(scopes, Substitute.For<IPluginArtifactRePull>(),
                    NullLogger<PluginArtifactBootReconciler>.Instance),
                new PluginOrphanArtifactBootReporter(new EfPluginInstallationRecords(scopes), options,
                    NullLogger<PluginOrphanArtifactBootReporter>.Instance),
                scopes, new TablePluginInstanceRowStore(scopes), new SafeModeState(false, null), startup, new ServingReplicaPhase(), TimeProvider.System, logger);

            await service.StartAsync(CancellationToken.None);
            await startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            await instances.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
            AssertEncryptedAndReadable(db, instanceId);
        }
        finally
        {
            provider.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Native_replica_broadcast_migrates_settings_before_reloading_instances()
    {
        using var db = TestDbContextFactory.Create(nameof(Native_replica_broadcast_migrates_settings_before_reloading_instances));
        var instanceId = Guid.NewGuid();
        await SeedAsync(db, instanceId);
        var provider = ScopedMigrator(db);
        var repoId = Guid.NewGuid();
        const string version = "1.0.0";
        var artifact = Path.Combine(Path.GetTempPath(), "reeve-native-broadcast-pass-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(artifact);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(artifact, InstalledPluginManifest.FileName),
                $$"""{"pluginTypeId":"{{PluginTypeId}}","loader":"native","dllAssetName":"native.dll","version":"{{version}}"}""");
            var manager = Substitute.For<IPluginInstanceManager>();
            manager.GetRunningInstanceIds(PluginTypeId).Returns([instanceId]);
            manager.ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
                .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(version));
            var rePull = Substitute.For<IPluginArtifactRePull>();
            rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(artifact));
            var nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
            nativeRegistrar.RegisterFromDirectoryAsync(artifact, version, Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
                .Returns(new NativeRegisterOutcome(true, PluginTypeId, null)
                {
                    Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(version),
                });
            var installer = new WasmHotInstaller(Substitute.For<IWasmRegistrar>(), manager,
                Substitute.For<IAutomationTriggerReloader>(), new FakeEnabledPluginInstanceIds(), rePull,
                nativeRegistrar, Registry(), provider.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
                NullLogger<WasmHotInstaller>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

            var outcome = await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), PluginTypeId, version, "Native", "origin"),
                CancellationToken.None);

            outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
            await manager.Received(1).ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
            AssertEncryptedAndReadable(db, instanceId);
        }
        finally
        {
            provider.Dispose();
            Directory.Delete(artifact, recursive: true);
        }
    }

    private static PluginRegistry Registry()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(PluginTypeId);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField(FieldName, "Webhook URL", PluginConfigFieldType.Text, true, true, null, null),
        ]);
        return new PluginRegistry(new Dictionary<string, IPluginFactory> { [PluginTypeId] = factory },
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    }

    private static async Task SeedAsync(ReeveDbContext db, Guid instanceId)
    {
        var now = DateTimeOffset.UtcNow;
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Native", false, now));
        db.IntegrationSettings.Add(new IntegrationSetting(Guid.NewGuid(), instanceId.ToString("N"), "settings",
            JsonSerializer.Serialize(new Dictionary<string, string> { [FieldName] = Secret }), now));
        await db.SaveChangesAsync();
    }

    private static ServiceProvider ScopedMigrator(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options =>
            options.UseNpgsql(db.Database.GetConnectionString()), ServiceLifetime.Scoped);
        services.AddSingleton<IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        services.AddScoped<PluginSensitiveConfigMigrator>();
        return services.BuildServiceProvider();
    }

    private static void AssertEncryptedAndReadable(ReeveDbContext db, Guid instanceId)
    {
        db.ChangeTracker.Clear();
        var valueJson = db.IntegrationSettings.AsNoTracking()
            .Single(row => row.IntegrationKey == instanceId.ToString("N")).ValueJson;
        using var json = JsonDocument.Parse(valueJson);
        var protectedValue = json.RootElement.GetProperty(FieldName).GetString()!;
        protectedValue.Should().NotContain(Secret).And.StartWith("enc:");
        TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings")
            .Unprotect(protectedValue[4..]).Should().Be(Secret);
    }
}
