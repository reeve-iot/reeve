using Reeve.PluginPackaging.Loading;
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledScopeEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string LazyDependencyTypeId = "lazy-dependency";
    private const string SourceId = "fixture-1";
    private protected static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private protected readonly List<string> files = [];
    private protected readonly List<string> stagedDirectories = [];
    private readonly List<PooledScope> opened = [];
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    private protected IPooledScopes Scopes => container.Services.GetRequiredService<IPooledScopes>();

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions { Transport = transport, PluginsDirectory = _root });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var scope in opened)
            {
                await scope.DisposeAsync().AsTask().WaitAsync(HangGuard);
            }

            await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }

                foreach (var file in files)
                {
                    File.Delete(file);
                }

                foreach (var directory in stagedDirectories)
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }
    }

    [Fact]
    public async Task A_scope_of_the_fixture_type_opens_and_closes_in_the_real_pool()
    {
        var replica = await container.ReplicaAsync();

        var first = await OpenAsync();
        container.Bindings.Find(first.BindingId, replica.ReplicaId).Should().NotBeNull();
        await first.DisposeAsync().AsTask().WaitAsync(HangGuard);
        var second = await OpenAsync();

        first.Ended.IsCancellationRequested.Should().BeTrue();
        container.Bindings.Find(first.BindingId, replica.ReplicaId).Should().BeNull();
        second.Ended.IsCancellationRequested.Should().BeFalse();
        second.BindingId.Should().NotBe(first.BindingId);
        second.ReplicaId.Should().Be(replica.ReplicaId);
    }

    [Fact]
    public async Task A_type_whose_registration_needs_a_missing_assembly_is_refused_before_a_scope_opens_naming_the_registration_and_the_assembly()
    {
        var failure = await OpenRefusedLazyPluginAsync(dependency: null);

        failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
        failure.Message.Should().Contain("LazyDependencyTriggers").And.Contain("Newtonsoft.Json");
        failure.Message.Should().NotContain(Path.DirectorySeparatorChar.ToString());
    }

    [Fact]
    public async Task A_type_whose_registration_needs_an_assembly_that_is_not_an_image_is_refused_naming_it_without_a_directory()
    {
        var failure = await OpenRefusedLazyPluginAsync(dependency: "not an assembly"u8.ToArray());

        failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
        failure.Message.Should().Contain("LazyDependencyTriggers").And.Contain("BadImageFormatException").And.Contain("Newtonsoft.Json");
        failure.Message.Should().NotContain(Path.DirectorySeparatorChar.ToString());
        failure.Message.Should().NotContain(Path.GetTempPath());
    }

    private async Task<PooledPluginCallException> OpenRefusedLazyPluginAsync(byte[]? dependency)
    {
        await container.ReplicaAsync();
        var staged = Directory.CreateTempSubdirectory("lazy-dependency-").FullName;
        stagedDirectories.Add(staged);
        var source = Path.GetDirectoryName(PoolFixtureAssemblies.PathOf("PluginWithLazyDependency"))!;
        foreach (var file in Directory.GetFiles(source).Where(file => !Path.GetFileName(file).StartsWith("Newtonsoft.Json", StringComparison.Ordinal)))
        {
            File.Copy(file, Path.Combine(staged, Path.GetFileName(file)));
        }

        if (dependency is not null)
        {
            await File.WriteAllBytesAsync(Path.Combine(staged, "Newtonsoft.Json.dll"), dependency, TestContext.Current.CancellationToken);
        }

        var open = () => OpenAsync(
            assemblyPath: Path.Combine(staged, "PluginWithLazyDependency.dll"),
            typeId: LazyDependencyTypeId,
            describedAssemblyPath: PoolFixtureAssemblies.PathOf("PluginWithLazyDependency"),
            withEgressGate: true);

        var refused = (await open.Should().ThrowAsync<PooledPluginCallException>()).Which;
        container.Grants.Count.Should().Be(0, "a refused open binds nothing, so no scope was opened for it");
        return refused;
    }

    [Fact]
    public async Task A_scope_and_an_instance_of_one_type_run_side_by_side()
    {
        var replica = await container.ReplicaAsync();
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        var scope = await OpenAsync();

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        await EchoAsync("while-scope-open");
        await scope.DisposeAsync().AsTask().WaitAsync(HangGuard);
        await EchoAsync("after-scope-closed");
        var another = await OpenAsync();
        (await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard)).Should().BeOfType<CallResult.Stopped>();

        await probe.WaitForLineAsync("stopped");
        await host.Events.Received(1).DeviceStateChangedAsync(SourceId, "\"while-scope-open\"", Arg.Any<CancellationToken>());
        await host.Events.Received(1).DeviceStateChangedAsync(SourceId, "\"after-scope-closed\"", Arg.Any<CancellationToken>());
        another.Ended.IsCancellationRequested.Should().BeFalse();
        container.Bindings.Find(another.BindingId, replica.ReplicaId).Should().NotBeNull();
        container.Bindings.FindInstance(_instanceId, replica.ReplicaId).Should().BeNull();
    }

    private protected static PluginEgressGate NewGate(Guid subjectId) =>
        new(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), LanOnlyThroughOwnerAddresses: false),
            FixtureTypeId, subjectId, null, NullLogger.Instance, new OpenEgressAlerts(), null, 4096);

    private protected ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private protected async Task<PooledScope> OpenAsync(
        string? assemblyPath = null, bool withEgressGate = false, string typeId = FixtureTypeId, string? describedAssemblyPath = null)
    {
        var declared = PluginDeclarations.Of(new PluginTypeDescriber().Describe(describedAssemblyPath ?? assemblyPath ?? PoolFixtureAssemblies.PathOf("PluginForPool"), typeId));
        var subjectId = Guid.NewGuid();
        var scopeHost = PoolHostFakes.Create();
        if (withEgressGate)
        {
            scopeHost.Host.TryGet<PluginEgressGate>().Returns(NewGate(subjectId));
        }

        var scope = await Scopes.OpenAsync(
            PooledFactories.ScopeRequest(
                typeId, assemblyPath ?? PoolFixtureAssemblies.PathOf("PluginForPool"), subjectId, scopeHost.Host, declaration: declared),
            CancellationToken.None).WaitAsync(HangGuard);
        opened.Add(scope);
        return scope;
    }

    private Task EchoAsync(string value)
    {
        var plugin = manager.GetInputPlugin(_instanceId) ?? throw new InvalidOperationException("The instance is not running.");
        return plugin.SendDeviceCommandAsync(SourceId, "echo", $"\"{value}\"", CancellationToken.None).WaitAsync(HangGuard);
    }
}

public sealed class PooledScopeEndToEndTestsOverPipes() : PooledScopeEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task A_scope_for_an_assembly_that_cannot_be_loaded_fails_as_the_instance_path_does_and_leaves_nothing_bound()
    {
        await container.ReplicaAsync();
        var notAssembly = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.dll");
        await File.WriteAllTextAsync(notAssembly, "not an assembly", TestContext.Current.CancellationToken);
        files.Add(notAssembly);
        var missing = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.dll");

        var unloadable = () => OpenAsync(assemblyPath: notAssembly, withEgressGate: true, describedAssemblyPath: PoolFixtureAssemblies.PathOf("PluginForPool"));
        var unreadable = () => OpenAsync(assemblyPath: missing, withEgressGate: true, describedAssemblyPath: PoolFixtureAssemblies.PathOf("PluginForPool"));

        (await unloadable.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        (await unreadable.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        container.Grants.Count.Should().Be(0, "a refused open leaves no egress grant, so no binding stays");
        var good = await OpenAsync(withEgressGate: true);
        container.Grants.Count.Should().Be(1);
        await good.DisposeAsync().AsTask().WaitAsync(HangGuard);
        container.Grants.Count.Should().Be(0);
    }

    [Fact]
    public async Task Killing_the_pool_ends_every_type_binding_and_releases_its_egress_grant()
    {
        var first = await container.ReplicaAsync();
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {first.ProcessId}");
        var gated = await OpenAsync(withEgressGate: true);
        var plain = await OpenAsync();
        container.Grants.Count.Should().Be(1);
        var restarts = new List<Guid>();
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = Substitute.For<IPluginInstanceManager>();
        forwarding.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                lock (restarts)
                {
                    restarts.Add(call.Arg<Guid>());
                }

                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(container.PoolDirectory);
        var recovery = container.NewLossRecovery(forwarding, observed);
        await recovery.StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(HangGuard);

        Kill(first);

        RequireOk(await restarted.Task.WaitAsync(HangGuard));
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        gated.Ended.IsCancellationRequested.Should().BeTrue();
        plain.Ended.IsCancellationRequested.Should().BeTrue();
        container.Grants.Count.Should().Be(0);
        container.Bindings.Find(gated.BindingId, first.ReplicaId).Should().BeNull();
        container.Bindings.Find(plain.BindingId, first.ReplicaId).Should().BeNull();
        lock (restarts)
        {
            restarts.Should().Equal(_instanceId);
        }
    }

    [Fact]
    public async Task A_scope_opened_after_the_relaunch_works()
    {
        var first = await container.ReplicaAsync();
        var before = await OpenAsync();
        var observed = new ObservedReplicas(container.PoolDirectory);
        await container.NewLossRecovery(Substitute.For<IPluginInstanceManager>(), observed).StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(HangGuard);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Lost.Register(() => lost.TrySetResult());
        var beforeEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        before.Ended.Register(() => beforeEnded.TrySetResult());

        Kill(first);
        await lost.Task.WaitAsync(HangGuard);
        var second = await container.ReplicaAsync();
        var after = await OpenAsync();

        second.ReplicaId.Should().NotBe(first.ReplicaId);
        await beforeEnded.Task.WaitAsync(HangGuard);
        after.ReplicaId.Should().Be(second.ReplicaId);
        after.Ended.IsCancellationRequested.Should().BeFalse();
        container.Bindings.Find(after.BindingId, second.ReplicaId).Should().NotBeNull();
        await after.DisposeAsync().AsTask().WaitAsync(HangGuard);
        container.Bindings.Find(after.BindingId, second.ReplicaId).Should().BeNull();
    }

    private static void Kill(PoolReplica replica)
    {
        using var child = Process.GetProcessById(replica.ProcessId);
        child.Kill();
    }
}

public sealed class PooledScopeEndToEndTestsOverWebSocket() : PooledScopeEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_scope_opened_and_an_instance_started_through_the_manager_run_in_the_connecting_process()
    {
        var replica = await container.ReplicaAsync();
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {container.ConnectedProcess!.ProcessId}");
        var scope = await OpenAsync();

        replica.PoolId.Should().Be(PoolHostContainer.ConnectingPoolId);
        replica.ProcessId.Should().Be(container.ConnectedProcess.ProcessId);
        scope.ReplicaId.Should().Be(replica.ReplicaId);
    }

    [Fact]
    public async Task A_scope_for_an_assembly_that_cannot_be_loaded_in_a_directory_of_its_own_fails_as_the_instance_path_does_and_leaves_nothing_bound()
    {
        await container.ReplicaAsync();
        var notAssembly = Path.Combine(Directory.CreateTempSubdirectory("scope-not-assembly-").FullName, "NotAssembly.dll");
        stagedDirectories.Add(Path.GetDirectoryName(notAssembly)!);
        await File.WriteAllTextAsync(notAssembly, "not an assembly", TestContext.Current.CancellationToken);
        var missing = Path.Combine(Directory.CreateTempSubdirectory("scope-missing-").FullName, "Missing.dll");
        stagedDirectories.Add(Path.GetDirectoryName(missing)!);

        var unloadable = () => OpenAsync(assemblyPath: notAssembly, withEgressGate: true, describedAssemblyPath: PoolFixtureAssemblies.PathOf("PluginForPool"));
        var unreadable = () => OpenAsync(assemblyPath: missing, withEgressGate: true, describedAssemblyPath: PoolFixtureAssemblies.PathOf("PluginForPool"));

        (await unloadable.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        var fetched = ConnectedPoolProcess.BuildsIn(container.ConnectedProcess!.FilesDirectory).Should().ContainSingle("the connecting pool fetched the build before it refused the file").Subject;
        Directory.GetFiles(fetched, "NotAssembly.dll", SearchOption.AllDirectories).Should().ContainSingle();
        (await unreadable.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        container.Grants.Count.Should().Be(0, "a refused open leaves no egress grant, so no binding stays");
        var good = await OpenAsync(withEgressGate: true);
        container.Grants.Count.Should().Be(1);
        await good.DisposeAsync().AsTask().WaitAsync(HangGuard);
        container.Grants.Count.Should().Be(0);
    }
}
