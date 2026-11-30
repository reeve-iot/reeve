using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WasmHotInstallerEnsureLocalTests
{
    private static WasmHotInstaller Build(
        IPluginArtifactRePull rePull,
        IWasmRegistrar registrar,
        IPluginInstanceManager? instanceManager = null,
        INativePluginTypeRegistrar? nativeTypeRegistrar = null,
        FakeEnabledPluginInstanceIds? enabled = null) =>
        new(
            registrar,
            instanceManager ?? Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IAutomationTriggerReloader>(),
            enabled ?? new FakeEnabledPluginInstanceIds(),
            rePull,
            nativeTypeRegistrar ?? Substitute.For<INativePluginTypeRegistrar>(),
            EmptyRegistry(),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static void WriteNativeManifest(string dir, string pluginTypeId) =>
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{pluginTypeId}}","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");

    [Fact]
    public async Task EnsureLocalAndActivate_repulls_then_registers_when_manifest_present()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "1.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            """{"pluginTypeId":"com.example.sink","loader":"wasm","moduleAssetName":"module.wasm","abiVersion":"1.0.0"}""");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, "com.example.sink", null)));

        var installer = Build(rePull, registrar);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.sink", version, "Block", "replica-B"),
                CancellationToken.None);

            await rePull.Received(1).EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>());
            await registrar.Received(1).RegisterOrReplaceAsync(
                Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == "com.example.sink"),
                version,
                Arg.Any<RegistryCommit>(),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_does_not_register_when_manifest_missing_on_disk()
    {
        var emptyDir = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        var repoId = Guid.NewGuid();

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, "9.9.9", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(emptyDir));
        var registrar = Substitute.For<IWasmRegistrar>();
        var installer = Build(rePull, registrar);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.x", "9.9.9", "Block", "replica-B"),
                CancellationToken.None);

            await registrar.DidNotReceiveWithAnyArgs().RegisterOrReplaceAsync(default!, default, default!, default);
        }
        finally
        {
            Directory.Delete(emptyDir, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_ignores_an_unparseable_repository_id()
    {
        var rePull = Substitute.For<IPluginArtifactRePull>();
        var registrar = Substitute.For<IWasmRegistrar>();
        var installer = Build(rePull, registrar);

        await installer.EnsureLocalAndActivateAsync(
            new PluginInstallEvent("not-a-guid", "com.example.x", "1.0.0", "Block", "replica-B"),
            CancellationToken.None);

        await rePull.DidNotReceiveWithAnyArgs().EnsureArtifactPresentAsync(default, default!, default);
        await registrar.DidNotReceiveWithAnyArgs().RegisterOrReplaceAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task EnsureLocalAndActivate_NATIVE_reloads_every_running_instance_and_never_hits_the_wasm_registrar()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-native-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        WriteNativeManifest(dir, "com.example.native");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));
        var registrar = Substitute.For<IWasmRegistrar>();

        var running1 = Guid.NewGuid();
        var running2 = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native")
            .Returns(new[] { running1, running2 });

        var installer = Build(rePull, registrar, instanceManager);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "Native", "replica-B"),
                CancellationToken.None);

            await rePull.Received(1).EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running1, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running2, Arg.Any<CancellationToken>());
            await registrar.DidNotReceiveWithAnyArgs().RegisterOrReplaceAsync(default!, default, default!, default);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_NATIVE_reloads_the_other_instances_when_one_reload_throws()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-native-fault-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        WriteNativeManifest(dir, "com.example.native");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));
        var registrar = Substitute.For<IWasmRegistrar>();

        var running1 = Guid.NewGuid();
        var faulting = Guid.NewGuid();
        var running3 = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native")
            .Returns(new[] { running1, faulting, running3 });
        instanceManager.ReloadPluginInstanceWithResultAsync(faulting, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("preflight rejected this instance", null));

        var installer = Build(rePull, registrar, instanceManager);

        try
        {
            var act = async () => await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "Native", "replica-B"),
                CancellationToken.None);

            await act.Should().NotThrowAsync();
            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running1, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(faulting, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running3, Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_NATIVE_touches_no_instance_when_none_is_enabled()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-native-empty-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        WriteNativeManifest(dir, "com.example.native");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));
        var registrar = Substitute.For<IWasmRegistrar>();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native").Returns(Array.Empty<Guid>());

        var installer = Build(rePull, registrar, instanceManager);

        try
        {
            var act = async () => await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "Native", "replica-B"),
                CancellationToken.None);

            await act.Should().NotThrowAsync();
            await instanceManager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
            await instanceManager.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
            await registrar.DidNotReceiveWithAnyArgs().RegisterOrReplaceAsync(default!, default, default!, default);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_NATIVE_starts_every_enabled_instance_not_running_here()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-native-start-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        WriteNativeManifest(dir, "com.example.native");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));

        var running = Guid.NewGuid();
        var faulting = Guid.NewGuid();
        var notRunning = Guid.NewGuid();
        var otherType = Guid.NewGuid();
        var enabled = new FakeEnabledPluginInstanceIds();
        enabled.Enable("com.example.native", running, faulting, notRunning);
        enabled.Enable("com.example.other", otherType);

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native").Returns([running]);
        instanceManager.StartInstanceWithResultAsync(faulting, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("start rejected this instance", null));

        var installer = Build(rePull, Substitute.For<IWasmRegistrar>(), instanceManager, enabled: enabled);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "Native", "replica-B"),
                CancellationToken.None);

            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>());
            await instanceManager.DidNotReceive().StartInstanceWithResultAsync(running, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).StartInstanceWithResultAsync(faulting, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).StartInstanceWithResultAsync(notRunning, Arg.Any<CancellationToken>());
            await instanceManager.DidNotReceive().StartInstanceWithResultAsync(otherType, Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_NATIVE_registers_the_type_on_a_peer_with_no_running_instances()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-native-register-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        WriteNativeManifest(dir, "com.example.native");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native").Returns(Array.Empty<Guid>());

        var nativeTypeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, "com.example.native", null));

        var installer = Build(rePull, Substitute.For<IWasmRegistrar>(), instanceManager, nativeTypeRegistrar);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "Native", "replica-B"),
                CancellationToken.None);

            _ = nativeTypeRegistrar.Received(1).RegisterFromDirectoryAsync(dir, version, Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>());
            await instanceManager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_NATIVE_still_reloads_instances_when_type_registration_declines()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-native-decline-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        WriteNativeManifest(dir, "com.example.native");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));

        var running = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native").Returns([running]);

        var nativeTypeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(false, "com.example.native", "entry_dll_missing"));

        var installer = Build(rePull, Substitute.For<IWasmRegistrar>(), instanceManager, nativeTypeRegistrar);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "Native", "replica-B"),
                CancellationToken.None);

            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_WASM_still_routes_to_the_registrar_and_does_not_reload_instances()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-wasm-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "1.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            """{"pluginTypeId":"com.example.sink","loader":"wasm","moduleAssetName":"module.wasm","abiVersion":"1.0.0"}""");

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, "com.example.sink", null)));

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        var installer = Build(rePull, registrar, instanceManager);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.sink", version, "Block", "replica-B"),
                CancellationToken.None);

            await registrar.Received(1).RegisterOrReplaceAsync(
                Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == "com.example.sink"),
                version,
                Arg.Any<RegistryCommit>(),
                Arg.Any<CancellationToken>());
            await instanceManager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
