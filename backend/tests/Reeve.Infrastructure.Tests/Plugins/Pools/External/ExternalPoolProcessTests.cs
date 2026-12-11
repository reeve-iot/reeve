using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Plugins.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Loading;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class ExternalPoolProcessTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string External = "garage";
    private const string LazyTypeId = "lazy-dependency";
    private const string LazyVersion = "2.0.0";
    private const string LazyFixture = "PluginWithLazyDependency";
    private const string UpdatedLazyFixture = "PluginWithLazyDependencyUpdated";
    private const string UpdatedLazyVersion = "3.0.0";
    private const string NeverLoadedFile = "runtimes/win-x64/native/libsodium.dll";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolAssignments assignments = new();
    private readonly TestHostApplicationLifetime lifetime = new();
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly TimerLog convergenceTime = new();
    private readonly GraceClock graceClock = new();
    private readonly List<ProbeFile> probes = [];
    private readonly List<PooledScope> opened = [];
    private PoolHostContainer container = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions
        {
            PluginsDirectory = _root,
            Lifetime = lifetime,
            Clock = graceClock,
            Replace = services =>
            {
                services.RemoveAll<IPoolAssignments>();
                services.AddSingleton<IPoolAssignments>(assignments);
            },
        });
        graceClock.RunAgainst(container.ExternalSessions);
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
            }
        }
    }

    [Fact]
    public async Task A_real_pool_host_connects_and_its_pool_is_published_beside_the_default_pool()
    {
        var defaultReplica = await container.ReplicaAsync();

        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);

        external.PoolId.Should().Be(External);
        external.ProcessId.Should().Be(process.ProcessId);
        external.ReplicaId.Should().NotBe(defaultReplica.ReplicaId);
        container.PoolDirectory.TryGetLocal(PoolIds.Default).Should().BeSameAs(defaultReplica);
        container.PoolDirectory.TryGetLocal(External).Should().BeSameAs(external);
        container.PoolDirectory.Published.Select(replica => replica.PoolId).Should().BeEquivalentTo([PoolIds.Default, External]);
    }

    [Fact]
    public async Task An_instance_of_a_type_assigned_to_the_external_pool_starts_there_and_answers_its_health()
    {
        var defaultReplica = await container.ReplicaAsync();
        assignments.Assign(FixtureTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {process.ProcessId}");

        PoolOfRunning().Should().Be(External);
        var plugin = (PooledPlugin)manager.GetLoadedPlugin(_instanceId)!;
        var healthCallsBefore = probe.Lines().Count(line => line == "health");
        plugin.GetHealth();
        await plugin.HealthSettled.WaitAsync(HangGuard);
        await probe.WaitForLineAsync("health", healthCallsBefore + 1);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        container.Bindings.InstancesBoundTo(external.ReplicaId).Should().Equal(_instanceId);
        container.Bindings.InstancesBoundTo(defaultReplica.ReplicaId).Should().BeEmpty();
        probe.Lines().Should().NotContain($"started {defaultReplica.ProcessId}");
    }

    [Fact]
    public async Task An_instance_in_the_external_pool_runs_from_files_the_pool_fetched()
    {
        assignments.Assign(LazyTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);
        var installed = InstallLazyFixture();
        var id = AddLazyInstance();

        RequireOk(await manager.StartInstanceWithResultAsync(id, CancellationToken.None).WaitAsync(HangGuard));

        var fetched = ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().ContainSingle().Subject;
        Fingerprint(fetched).Should().Equal(BuildFilesOf(installed));
        var plugin = (PooledPlugin)manager.GetLoadedPlugin(id)!;
        await plugin.HealthSettled.WaitAsync(HangGuard);

        var away = installed + ".away";
        Directory.Move(installed, away);
        try
        {
            var afterMove = await AssertHealthyAsync(id);
            afterMove.Message.Should().Be("read 2");
        }
        finally
        {
            Directory.Move(away, installed);
        }
    }

    [Fact]
    public async Task An_update_of_a_type_in_the_external_pool_fetches_the_new_build_beside_the_old_one_and_the_instance_runs_the_new_code()
    {
        assignments.Assign(LazyTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);
        var installedBefore = InstallLazyFixture();
        var id = AddLazyInstance();
        RequireOk(await manager.StartInstanceWithResultAsync(id, CancellationToken.None).WaitAsync(HangGuard));
        var oldBuild = ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().ContainSingle().Subject;
        var oldFingerprint = Fingerprint(oldBuild);
        (await AssertHealthyAsync(id)).Message.Should().StartWith("read ");
        var installedAfter = InstallLazyFixture(UpdatedLazyVersion, PoolFixtureAssemblies.PathOf(UpdatedLazyFixture, LazyFixture), DateTimeOffset.UtcNow.AddMinutes(5));

        RequireOk(await manager.ReloadPluginInstanceWithResultAsync(id, CancellationToken.None).WaitAsync(HangGuard));

        var builds = ConnectedPoolProcess.BuildsIn(process.FilesDirectory);
        builds.Should().HaveCount(2).And.Contain(oldBuild);
        var newBuild = builds.Single(build => build != oldBuild);
        Fingerprint(newBuild).Should().Equal(BuildFilesOf(installedAfter));
        Fingerprint(newBuild).Should().NotEqual(oldFingerprint);
        Fingerprint(oldBuild).Should().Equal(oldFingerprint).And.Equal(BuildFilesOf(installedBefore));
        (await AssertHealthyAsync(id)).Message.Should().StartWith("updated read ");
    }

    [Fact]
    public async Task An_update_that_keeps_the_entry_bytes_serves_a_scope_opened_after_it_from_the_new_build()
    {
        assignments.Assign(LazyTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);
        var before = InstallLazyFixture();
        var after = InstallLazyFixture(UpdatedLazyVersion, PoolFixtureAssemblies.PathOf(LazyFixture), DateTimeOffset.UtcNow.AddMinutes(5));
        File.Delete(Path.Combine(after, "Newtonsoft.Json.dll"));
        var scopeBefore = await OpenLazyScopeAsync(Path.Combine(before, LazyFixture + ".dll"));
        await ActivateLazySubscriberAsync(scopeBefore);
        var scopeAfter = await OpenLazyScopeAsync(Path.Combine(after, LazyFixture + ".dll"));

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => ActivateLazySubscriberAsync(scopeAfter));

        failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
        failure.Message.Should().Contain("LazyDependencyAlertSubscriber").And.Contain("Newtonsoft.Json");
        ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().HaveCount(2, "the pool fetched the updated build beside the first");
        scopeBefore.Ended.IsCancellationRequested.Should().BeFalse();
        scopeAfter.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_file_changed_in_the_pools_directory_is_refused_at_the_next_start()
    {
        assignments.Assign(LazyTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);
        var installed = InstallLazyFixture();
        var first = AddLazyInstance();
        RequireOk(await manager.StartInstanceWithResultAsync(first, CancellationToken.None).WaitAsync(HangGuard));
        var fetched = ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().ContainSingle().Subject;
        await File.WriteAllTextAsync(Path.Combine(fetched, NeverLoadedFile), "changed");
        var second = AddLazyInstance();

        var result = await manager.StartInstanceWithResultAsync(second, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Contain(NeverLoadedFile).And.Contain("Restart the pool");
        failed.Reason.Should().NotContain(process.FilesDirectory).And.NotContain(installed);
        manager.GetLoadedPlugin(second).Should().BeNull();
        await AssertHealthyAsync(first);
    }

    [Fact]
    public async Task A_fresh_pool_process_starts_with_an_empty_directory_and_fetches_again()
    {
        assignments.Assign(LazyTypeId, External);
        var filesBase = Path.Combine(_root, "pool-files");
        var first = await container.StartExternalPoolAsync(External, filesBase);
        var firstReplica = await container.ExternalReplicaAsync(External);
        InstallLazyFixture();
        RequireOk(await manager.StartInstanceWithResultAsync(AddLazyInstance(), CancellationToken.None).WaitAsync(HangGuard));
        ConnectedPoolProcess.BuildsIn(first.FilesDirectory).Should().ContainSingle();
        var unpublished = container.Logs.WhenLoggedAsync((_, message) =>
            message.Contains($"Pool {External} replica {firstReplica.ReplicaId.Value}", StringComparison.Ordinal)
            && message.Contains("is not connected", StringComparison.Ordinal));
        var graceTimer = graceClock.ExpectGraceTimer();
        using (var child = System.Diagnostics.Process.GetProcessById(first.ProcessId))
        {
            child.Kill();
        }

        await unpublished.WaitAsync(HangGuard);
        await graceTimer.WaitAsync(HangGuard);
        graceClock.PassGrace();
        var second = await container.StartExternalPoolAsync(External, filesBase);
        var secondReplica = await container.ExternalReplicaAsync(External);

        secondReplica.ReplicaId.Should().NotBe(firstReplica.ReplicaId);
        Directory.EnumerateFileSystemEntries(second.FilesDirectory).Should().BeEmpty("a fresh pool process starts with an empty directory");
        RequireOk(await manager.StartInstanceWithResultAsync(AddLazyInstance(), CancellationToken.None).WaitAsync(HangGuard));
        ConnectedPoolProcess.BuildsIn(second.FilesDirectory).Should().ContainSingle();
    }

    [Fact]
    public async Task A_type_moves_from_the_default_pool_to_the_external_pool_and_back()
    {
        var defaultReplica = await container.ReplicaAsync();
        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {defaultReplica.ProcessId}");
        var scopeInDefault = await OpenScopeAsync();
        ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().BeEmpty("the default pool's instance fetched nothing into the external pool");

        assignments.Assign(FixtureTypeId, External);
        await ConvergeWithoutDeferralAsync();
        await probe.WaitForLineAsync($"started {process.ProcessId}");
        var fetched = ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().ContainSingle("the move fetched the build into the external pool").Subject;
        Fingerprint(fetched).Should().Equal(BuildFilesOf(Path.Combine(_root, "repo", "1.0.0")));
        var scopeInExternal = await OpenScopeAsync();

        PoolOfRunning().Should().Be(External);
        container.Bindings.InstancesBoundTo(external.ReplicaId).Should().Equal(_instanceId);
        container.Bindings.InstancesBoundTo(defaultReplica.ReplicaId).Should().BeEmpty();
        scopeInDefault.ReplicaId.Should().Be(defaultReplica.ReplicaId);
        scopeInDefault.Ended.IsCancellationRequested.Should().BeTrue();
        scopeInExternal.ReplicaId.Should().Be(external.ReplicaId);
        scopeInExternal.Ended.IsCancellationRequested.Should().BeFalse();

        assignments.Assign(FixtureTypeId, PoolIds.Default);
        await ConvergeWithoutDeferralAsync();
        await probe.WaitForLineAsync($"started {defaultReplica.ProcessId}", 2);
        var scopeBack = await OpenScopeAsync();

        PoolOfRunning().Should().Be(PoolIds.Default);
        container.Bindings.InstancesBoundTo(defaultReplica.ReplicaId).Should().Equal(_instanceId);
        container.Bindings.InstancesBoundTo(external.ReplicaId).Should().BeEmpty();
        scopeInExternal.Ended.IsCancellationRequested.Should().BeTrue();
        scopeBack.ReplicaId.Should().Be(defaultReplica.ReplicaId);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task When_the_external_pool_s_process_is_killed_during_a_call_the_call_fails_with_the_pool_cause_and_the_pool_is_unpublished()
    {
        assignments.Assign(FixtureTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {process.ProcessId}");
        var neverWrittenGate = Path.ChangeExtension(probe.Path, ".gate");
        var inFlight = manager.GetInputPlugin(_instanceId)!.SendDeviceCommandAsync("fixture-1", $"block:{neverWrittenGate}", "null", CancellationToken.None);
        await probe.WaitForLineAsync("blocking");
        var unpublished = container.Logs.WhenLoggedAsync((_, message) =>
            message.Contains($"Pool {External} replica {external.ReplicaId.Value}", StringComparison.Ordinal)
            && message.Contains("is not connected", StringComparison.Ordinal));

        using (var child = System.Diagnostics.Process.GetProcessById(process.ProcessId))
        {
            child.Kill();
        }

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => inFlight.WaitAsync(HangGuard));
        await unpublished.WaitAsync(HangGuard);
        var health = (await HealthView().ReadAsync([Instance()], CancellationToken.None))[_instanceId];

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Contain($"'{External}'").And.Contain("not connected");
        container.PoolDirectory.TryGetLocal(External).Should().BeNull();
        container.PoolDirectory.Of(External).Should().Match<PoolPresence>(presence => presence.Replica == null && presence.EverPublished);
        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Cause.Should().Be(PluginHealthCause.Pool);
        health.Message.Should().Contain($"'{External}'").And.Contain("not connected");
    }

    [Fact]
    public async Task A_fresh_process_is_refused_while_the_first_one_s_slot_is_held()
    {
        var first = await container.StartExternalPoolAsync(External);
        var published = await container.ExternalReplicaAsync(External);

        var second = await container.StartExternalPoolAsync(External);
        await second.WaitForErrorAsync("pool_already_connected");

        await second.WaitForErrorAsync("pool_already_connected", 2);

        container.HoldsNoExternalToken(second.ErrorText).Should().BeTrue("the refused process writes no token");
        second.HasExited.Should().BeFalse("a refused pool keeps retrying");
        await second.DisposeAsync();
        container.PoolDirectory.TryGetLocal(External).Should().BeSameAs(published);
        first.HasExited.Should().BeFalse();
    }

    [Fact]
    public async Task When_the_container_s_host_begins_to_stop_the_external_pool_s_process_exits_with_zero()
    {
        var process = await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);

        await lifetime.SignalStoppingAsync();

        (await process.ExitCodeAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_rotated_token_ends_the_pool_process_with_exit_code_0_and_a_line_that_names_the_rotation_and_no_Error()
    {
        await container.NewLossRecovery(Substitute.For<IPluginInstanceManager>()).StartAsync(CancellationToken.None);
        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);

        var graceTimer = graceClock.ExpectGraceTimer();
        var closed = await container.ExternalSessions.CloseAsync(External, "its token was rotated").WaitAsync(HangGuard);
        var exitCode = await process.ExitCodeAsync();

        container.HoldsNoExternalToken(process.ErrorText).Should().BeTrue("the pool writes no token");
        await graceTimer.WaitAsync(HangGuard);
        graceClock.PassGrace();
        await container.Logs.WhenLoggedAsync((_, message) => message.StartsWith($"Pool {External} was ", StringComparison.Ordinal)).WaitAsync(HangGuard);
        closed.Should().BeTrue();
        exitCode.Should().Be(0);
        process.ErrorText.Should().Contain($"The backend asked the pool {External} to shut down: its token was rotated. The pool ends with exit code 0.");
        process.ErrorText.Should().NotContain("fail:").And.NotContain("crit:").And.NotContain("The session ended with");
        var walk = container.Logs.Categorized.Single(entry => entry.Category == typeof(PoolLossRecovery).FullName && entry.Message.StartsWith($"Pool {External} was ", StringComparison.Ordinal));
        walk.Level.Should().Be(LogLevel.Information);
        walk.Message.Should().Be($"Pool {External} was closed (its token was rotated); restarting its 0 plugin instances.");
        container.Logs.Categorized.Should().NotContain(entry => entry.Category == typeof(PoolLossRecovery).FullName && entry.Level >= LogLevel.Warning);
        container.ExternalSessions.TryTakeCloseReason(external.ReplicaId, out _).Should().BeFalse("the walk took the reason");
    }

    private string InstallLazyFixture() =>
        InstallLazyFixture(LazyVersion, PoolFixtureAssemblies.PathOf(LazyFixture), DateTimeOffset.UtcNow);

    private string InstallLazyFixture(string version, string builtAssemblyPath, DateTimeOffset installedAt)
    {
        var installed = Path.Combine(_root, "repo", version);
        var built = Path.GetDirectoryName(builtAssemblyPath)!;
        foreach (var file in Directory.EnumerateFiles(built, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(installed, Path.GetRelativePath(built, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        DeclaredManifests.Write(installed, Path.Combine(installed, LazyFixture + ".dll"), LazyTypeId, version);
        using var db = NewDb();
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), LazyTypeId, version, Guid.NewGuid(), installedAt));
        db.SaveChanges();
        return installed;
    }

    private Guid AddLazyInstance()
    {
        var id = Guid.NewGuid();
        using var db = NewDb();
        db.PluginInstances.Add(new PluginInstance(id, LazyTypeId, "Lazy", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
        return id;
    }

    private async Task<PluginHealthReport> AssertHealthyAsync(Guid id)
    {
        var plugin = (PooledPlugin)manager.GetLoadedPlugin(id)!;
        plugin.GetHealth();
        await plugin.HealthSettled.WaitAsync(HangGuard);
        var report = plugin.GetHealth();
        report.Status.Should().Be(PluginHealthStatus.Healthy);
        return report;
    }

    private static IReadOnlyDictionary<string, string> BuildFilesOf(string installed) =>
        PluginBuildDigest.Files(installed).ToDictionary(file => file.RelativePath, file => Sha256Of(file.FullPath));

    private static IReadOnlyDictionary<string, string> Fingerprint(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(
            file => Path.GetRelativePath(directory, file).Replace('\\', '/'),
            Sha256Of);

    private static string Sha256Of(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class GraceClock : TimeProvider
    {
        private readonly FakeTimeProvider grace = new();
        private readonly object gate = new();
        private TaskCompletionSource? expected;
        private IExternalPoolSessions? sessions;

        public Task ExpectGraceTimer()
        {
            lock (gate)
            {
                expected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return expected.Task;
            }
        }

        public void RunAgainst(IExternalPoolSessions sessions) => this.sessions = sessions;

        public void PassGrace() => grace.Advance(sessions!.Grace);

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow();

        public override long GetTimestamp() => System.GetTimestamp();

        public override long TimestampFrequency => System.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TaskCompletionSource? signal = null;
            lock (gate)
            {
                if (sessions is not null && dueTime == sessions.Grace && expected is not null)
                {
                    signal = expected;
                    expected = null;
                }
            }

            if (signal is null)
            {
                return System.CreateTimer(callback, state, dueTime, period);
            }

            var timer = grace.CreateTimer(callback, state, dueTime, period);
            signal.TrySetResult();
            return timer;
        }
    }

    private async Task ConvergeWithoutDeferralAsync()
    {
        var deferred = convergenceTime.TimerWithDue(new PluginsOptions().TypeCatchUpRetryDelay);
        var run = Convergence().RunAsync(CancellationToken.None);

        (await Task.WhenAny(run, deferred).WaitAsync(HangGuard)).Should().BeSameAs(run, "no pass was deferred to a retry");
        await run;
    }

    private PluginPoolAssignmentConvergence Convergence()
    {
        _records.MarkBootFinished();
        return new(
            container.Services.GetRequiredService<IMisplacedScopes>(), manager, _records, new SafeModeState(false, null),
            Options.Create(new PluginsOptions()), convergenceTime, NullLogger<PluginPoolAssignmentConvergence>.Instance, _lifetime);
    }

    private PluginInstance Instance() => new(_instanceId, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow);

    private PluginHealthView HealthView()
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(false);
        var workloads = Substitute.For<IWorkloadInstanceRepository>();
        workloads.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        return new PluginHealthView(
            manager, new ReplicaIdentity("replica-A"), coordination, Substitute.For<IReplicaRosterReader>(), workloads,
            Substitute.For<IAdapterSessionPresence>(), Substitute.For<IWorkloadPresenceStore>(), TimeProvider.System,
            new PoolAbsenceRule(PooledRegistry(), assignments, container.PoolDirectory, TimeProvider.System, StartedHosts.StartedNow(TimeProvider.System), TestPoolLaunches.Child()), TestPoolLaunches.ChildFailures(), NullLogger<PluginHealthView>.Instance);
    }

    private PluginRegistry PooledRegistry()
    {
        var selected = (PooledTypeSelection.Selected)container.Types.FactoryAt(FixtureTypeId, Directory.GetFiles(Path.Combine(_root, "repo"), "PluginForPool.dll", SearchOption.AllDirectories).Single());
        return new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [FixtureTypeId] = selected.Factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
    }

    private string? PoolOfRunning() => ((PooledPlugin)manager.GetLoadedPlugin(_instanceId)!).PoolId;

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private static Task ActivateLazySubscriberAsync(PooledScope scope) =>
        scope.CallAsync(
            AlertTargets.Activate,
            new AlertActivateRequest("PluginWithLazyDependency.LazyDependencyAlertSubscriber"),
            PoolPluginJson.Default.AlertActivateRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            CancellationToken.None).WaitAsync(HangGuard);

    private async Task<PooledScope> OpenLazyScopeAsync(string assemblyPath)
    {
        var declared = PluginDeclarations.Of(new PluginTypeDescriber().Describe(PoolFixtureAssemblies.PathOf(LazyFixture), LazyTypeId));
        var scope = await container.Services.GetRequiredService<IPooledScopes>().OpenAsync(
            PooledFactories.ScopeRequest(LazyTypeId, assemblyPath, Guid.NewGuid(), PoolHostFakes.Create().Host, declaration: declared),
            CancellationToken.None).WaitAsync(HangGuard);
        opened.Add(scope);
        return scope;
    }

    private async Task<PooledScope> OpenScopeAsync()
    {
        var assemblyPath = PoolFixtureAssemblies.PathOf("PluginForPool");
        var declared = PluginDeclarations.Of(new PluginTypeDescriber().Describe(assemblyPath, FixtureTypeId));
        var scope = await container.Services.GetRequiredService<IPooledScopes>().OpenAsync(
            PooledFactories.ScopeRequest(FixtureTypeId, assemblyPath, Guid.NewGuid(), PoolHostFakes.Create().Host, declaration: declared),
            CancellationToken.None).WaitAsync(HangGuard);
        opened.Add(scope);
        return scope;
    }
}
