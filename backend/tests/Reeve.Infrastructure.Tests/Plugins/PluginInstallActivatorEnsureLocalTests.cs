using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallActivatorEnsureLocalTests
{
    private static PluginInstallActivator Build(
        IPluginArtifactRePull rePull,
        IPluginInstanceManager? instanceManager = null,
        INativePluginTypeRegistrar? nativeTypeRegistrar = null,
        FakeEnabledPluginInstanceIds? enabled = null) =>
        new(
            instanceManager ?? Substitute.For<IPluginInstanceManager>(),
            enabled ?? new FakeEnabledPluginInstanceIds(),
            rePull,
            nativeTypeRegistrar ?? Substitute.For<INativePluginTypeRegistrar>(),
            EmptyRegistry(),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<PluginInstallActivator>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));

    private static void WriteNativeManifest(string dir, string pluginTypeId) =>
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{pluginTypeId}}","dllAssetName":"plugin.dll","version":"5.0.0"}""");

    [Fact]
    public async Task EnsureLocalAndActivate_ignores_an_unparseable_repository_id()
    {
        var rePull = Substitute.For<IPluginArtifactRePull>();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        var installer = Build(rePull, instanceManager);

        await installer.EnsureLocalAndActivateAsync(
            new PluginInstallEvent("not-a-guid", "com.example.x", "1.0.0", "replica-B"),
            CancellationToken.None);

        await rePull.DidNotReceiveWithAnyArgs().EnsureArtifactPresentAsync(default, default!, default);
        await instanceManager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task EnsureLocalAndActivate_reloads_every_running_instance()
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

        var running1 = Guid.NewGuid();
        var running2 = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native")
            .Returns(new[] { running1, running2 });

        var installer = Build(rePull, instanceManager);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "replica-B"),
                CancellationToken.None);

            await rePull.Received(1).EnsureArtifactPresentAsync(repoId, version, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running1, Arg.Any<CancellationToken>());
            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running2, Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_reloads_the_other_instances_when_one_reload_throws()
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

        var running1 = Guid.NewGuid();
        var faulting = Guid.NewGuid();
        var running3 = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native")
            .Returns(new[] { running1, faulting, running3 });
        instanceManager.ReloadPluginInstanceWithResultAsync(faulting, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("preflight rejected this instance", null));

        var installer = Build(rePull, instanceManager);

        try
        {
            var act = async () => await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "replica-B"),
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
    public async Task EnsureLocalAndActivate_touches_no_instance_when_none_is_enabled()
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

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetRunningInstanceIds("com.example.native").Returns(Array.Empty<Guid>());

        var installer = Build(rePull, instanceManager);

        try
        {
            var act = async () => await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "replica-B"),
                CancellationToken.None);

            await act.Should().NotThrowAsync();
            await instanceManager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
            await instanceManager.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureLocalAndActivate_starts_every_enabled_instance_not_running_here()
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

        var installer = Build(rePull, instanceManager, enabled: enabled);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "replica-B"),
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
    public async Task EnsureLocalAndActivate_registers_the_type_on_a_peer_with_no_running_instances()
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

        var installer = Build(rePull, instanceManager, nativeTypeRegistrar);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "replica-B"),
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
    public async Task EnsureLocalAndActivate_still_reloads_instances_when_type_registration_declines()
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

        var installer = Build(rePull, instanceManager, nativeTypeRegistrar);

        try
        {
            await installer.EnsureLocalAndActivateAsync(
                new PluginInstallEvent(repoId.ToString("D"), "com.example.native", version, "replica-B"),
                CancellationToken.None);

            await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
