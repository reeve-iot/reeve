using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledInstanceMoveTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string InstalledVersion = "1.0.0";
    private const string FixtureAssembly = "PluginForPool/PluginForPool";
    private const string UpdatedVersion = "2.0.0";
    private const string EchoBlockId = "pool-fixture.echo";
    private const string SecondPool = "second";
    private const string ThirdPool = "third";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly RecordingLog<PluginPoolAssignmentConvergence> log = new();
    private readonly RecordingLog<PooledTypeVerification> verificationLog = new();
    private readonly Reeve.Infrastructure.Tests.Plugins.Cluster.TimerLog convergenceTime = new();
    private readonly PooledPartsRig partsRig = new();
    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never();
    private PooledRig rig = null!;
    private PluginInstanceManager? manager;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        rule.PlacedBy(rig.Assignments);
        HostServicesAre(PoolHostFakes.Create().Host);
    }

    public async ValueTask DisposeAsync()
    {
        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
        }

        await rig.DisposeAsync();
        partsRig.Dispose();
    }

    [Fact]
    public async Task An_instance_in_default_whose_type_is_assigned_to_the_second_pool_is_reloaded_and_binds_there_and_the_walk_is_settled_afterwards()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        Running.Misplaced().Should().ContainSingle().Which.Should().Be(new MisplacedInstance(_instanceId, FixtureTypeId, PoolIds.Default, SecondPool));

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(SecondPool);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        Running.Misplaced().Should().BeEmpty();
        log.At(LogLevel.Information).Should().ContainSingle().Which
            .Should().Contain(FixtureTypeId).And.Contain(_instanceId.ToString()).And.Contain("'default'").And.Contain("'second'");
        log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_move_into_a_pool_this_replica_does_not_host_stops_the_copy_and_keeps_no_refusal()
    {
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        rule.HostedElsewhere(SecondPool);
        rig.Replicas.TryGetLocal(SecondPool).Should().BeNull();

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);

        manager!.IsInstanceRunning(_instanceId).Should().BeFalse();
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        Occurrences(FixtureTypeId).Should().BeEmpty();
        Running.Misplaced().Should().BeEmpty();
        log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_moved_to_a_pool_that_connects_from_outside_starts_there_from_that_pools_copy()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        rig.Assignments.Assign(FixtureTypeId, SecondPool);

        await StartAsync();

        PoolOfRunning().Should().Be(SecondPool);
        var create = second.Calls.RequestsTo<CreateInstanceRequest>(LifecycleTargets.Create).Should().ContainSingle().Which;
        create.Grant.FilesDigest.Should().NotBeNullOrEmpty();
        create.Grant.AssemblyPath.Should().Be("PluginForPool.dll", "the pool is told the entry within the build, never the backend's directory");
        Directory.EnumerateFiles(second.FilesRoot, "PluginForPool.dll", SearchOption.AllDirectories).Should().ContainSingle("the pool holds its own copy");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task An_update_of_a_type_assigned_to_a_pool_that_connects_from_outside_describes_and_creates_with_a_new_digest_while_the_old_digest_is_still_offered()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types(RealVerification()));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        var oldDigest = second.Calls.RequestsTo<CreateInstanceRequest>(LifecycleTargets.Create).Should().ContainSingle().Which.Grant.FilesDigest;
        Install(UpdatedVersion, FixtureAssembly, FixtureTypeId);
        var updatedDirectory = Path.Combine(_root, "repo", UpdatedVersion);
        var updatedEntry = Path.Combine(updatedDirectory, "PluginForPool.dll");
        using (var entry = new FileStream(updatedEntry, FileMode.Append))
        {
            entry.Write([0x00, 0x01, 0x02, 0x03]);
        }

        DeclaredManifests.Write(updatedDirectory, updatedEntry, FixtureTypeId, UpdatedVersion);
        using (var db = NewDb())
        {
            db.PluginInstallations.Add(new Reeve.Domain.Entities.PluginInstallation(
                Guid.NewGuid(), FixtureTypeId, UpdatedVersion, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(5)));
            db.SaveChanges();
        }

        RequireOk(await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));

        var creates = second.Calls.RequestsTo<CreateInstanceRequest>(LifecycleTargets.Create);
        creates.Should().HaveCount(2);
        var newDigest = creates[1].Grant.FilesDigest;
        oldDigest.Should().NotBeNullOrEmpty();
        newDigest.Should().NotBeNullOrEmpty().And.NotBe(oldDigest);
        second.Calls.RequestsTo<DescribeTypeRequest>(LifecycleTargets.Describe).Select(request => request.FilesDigest)
            .Should().Contain(newDigest).And.Contain(oldDigest);
        rig.Offers.Find(second.ReplicaId, FixtureTypeId, oldDigest!).Should().NotBeNull("the old build is still served");
        rig.Offers.Find(second.ReplicaId, FixtureTypeId, newDigest!).Should().NotBeNull();
        Directory.EnumerateFiles(second.FilesRoot, "PluginForPool.dll", SearchOption.AllDirectories).Should().HaveCount(2, "the pool holds both builds");
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(SecondPool);
    }

    [Fact]
    public async Task A_type_moved_back_to_the_default_pool_starts_from_the_backends_path()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        await StartAsync();
        PoolOfRunning().Should().Be(SecondPool);
        rig.Assignments.Assign(FixtureTypeId, PoolIds.Default);

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(PoolIds.Default);
        var create = rig.Calls.RequestsTo<CreateInstanceRequest>(LifecycleTargets.Create).Should().ContainSingle().Which;
        create.Grant.FilesDigest.Should().BeNull();
        create.Grant.AssemblyPath.Should().StartWith(_root).And.EndWith("PluginForPool.dll");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task An_instance_whose_type_the_second_pool_refuses_keeps_running_in_default_and_the_walk_stays_unsettled_with_the_refusal_reported_once_and_the_parts_of_the_type_withdrawn()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        var verification = RealVerification();
        var parts = new PluginPartsDescriptor(
            [PooledPartsRig.FixtureBlock(EchoBlockId)], [PooledTriggerFactoryTests.Descriptor("pool-fixture.one")], [new AlertSubscriberDescriptor("Fixture.Alerts.One")]);
        var registrar = RegistrarOf(parts);
        await registrar.RegisterBootAsync(CancellationToken.None);
        partsRig.Blocks.Find(EchoBlockId).Should().NotBeNull("the parts were registered before the refusal");
        verification.Refused += registrar.Withdraw;
        await StartRunningAsync(verification);
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        second.Calls.FailCalls(LifecycleTargets.Describe, new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly exports no plugin type 'pool-fixture'."));
        using var superseded = new CancellationTokenSource();

        var run = Convergence().RunAsync(superseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);
        await registrar.Withdrawn(FixtureTypeId).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay);
        await convergenceTime.TimerWithDue(RetryDelay * 2).WaitAsync(HangGuard);

        run.IsCompleted.Should().BeFalse("the walk left the instance misplaced");
        manager!.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(PoolIds.Default);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(_instanceId);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(0, "a refusal keeps the old copy");
        second.Calls.CountOf(LifecycleTargets.Describe).Should().Be(1, "the refusal is kept and the second walk does not describe again");
        partsRig.Blocks.Find(EchoBlockId).Should().BeNull();
        partsRig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        partsRig.AlertSubscribers.Replacements.Last().Types.Should().BeEmpty();
        verificationLog.At(LogLevel.Error).Should().ContainSingle();
        await _audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.load.rejected"), Arg.Any<CancellationToken>());
        var warnings = log.At(LogLevel.Warning);
        warnings.Should().NotBeEmpty().And.OnlyContain(line =>
            line.Contains(FixtureTypeId, StringComparison.Ordinal) && line.Contains(_instanceId.ToString(), StringComparison.Ordinal)
            && line.Contains("'default'", StringComparison.Ordinal) && line.Contains("'second'", StringComparison.Ordinal));
        Running.Misplaced().Should().ContainSingle();
        await superseded.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_reload_of_a_type_with_egress_in_an_outside_pool_without_the_section_keeps_the_old_copy_running()
    {
        await using var parts = await PooledEgressParts.StartAsync(
            grantStore: new FixedGrantStore([PluginPermissions.HttpOutbound]), scopes: InstallRecordScopes());
        var second = await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture([PluginPermissions.HttpOutbound]);
        SetConfig();
        manager = NewManager(pooledTypes: Types(egress: parts.Access));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        rig.Assignments.Assign(FixtureTypeId, SecondPool);

        var (_, completion) = manager.RequestReloadForPool(_instanceId, SecondPool);
        var outcome = await completion.WaitAsync(HangGuard);

        var refused = outcome.Result.Should().BeOfType<CallResult.Failed>().Subject;
        refused.IsRefusal.Should().BeTrue();
        refused.Reason.Should().Be(PooledCallFailures.ProxyAddressMissing(FixtureTypeId, SecondPool).Message);
        refused.RepeatsOnBoot.Should().BeFalse();
        refused.Version.Should().Be(InstalledVersion, "the refusal is the version's own, as the start's refusal is");
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(PoolIds.Default);
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(0);
        second.Calls.CountOf(LifecycleTargets.Describe).Should().Be(0);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_reload_of_a_type_with_egress_in_an_outside_pool_with_the_section_moves_the_instance()
    {
        await using var parts = await PooledEgressParts.StartAsync(
            new PoolEgressProxyOptions { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = "egress.pools.test" },
            new FixedGrantStore([PluginPermissions.HttpOutbound]), InstallRecordScopes());
        await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture([PluginPermissions.HttpOutbound]);
        SetConfig();
        manager = NewManager(pooledTypes: Types(egress: parts.Access));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        rig.Assignments.Assign(FixtureTypeId, SecondPool);

        var (_, completion) = manager.RequestReloadForPool(_instanceId, SecondPool);
        var outcome = await completion.WaitAsync(HangGuard);

        outcome.Result.Should().BeOfType<CallResult.Ok>();
        PoolOfRunning().Should().Be(SecondPool);
    }

    [Fact]
    public async Task A_reload_whose_grant_cannot_be_read_still_verifies_its_target_before_the_stop()
    {
        await using var parts = await PooledEgressParts.StartAsync(grantStore: new FailingGrantStore(), scopes: InstallRecordScopes());
        await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture([PluginPermissions.HttpOutbound]);
        SetConfig();
        manager = NewManager(pooledTypes: Types(egress: parts.Access));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        var judging = rig.Verifications.HoldNextVerificationIn(SecondPool);

        var (_, completion) = manager.RequestReloadForPool(_instanceId, SecondPool);
        await judging.Reached;

        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(0, "the verification is judged before anything stops");
        judging.Release();
        (await completion.WaitAsync(HangGuard)).Result.Should().BeOfType<CallResult.Ok>();
        PoolOfRunning().Should().Be(SecondPool);
    }

    [Fact]
    public async Task A_move_refused_across_three_walks_records_one_occurrence()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync(RealVerification());
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        second.Calls.FailCalls(LifecycleTargets.Describe, new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly exports no plugin type 'pool-fixture'."));
        using var superseded = new CancellationTokenSource();

        var run = Convergence().RunAsync(superseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay);
        await convergenceTime.TimerWithDue(RetryDelay * 2).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay * 2);
        await convergenceTime.TimerWithDue(RetryDelay * 4).WaitAsync(HangGuard);

        InstanceOccurrences().Should().ContainSingle().Which.Count.Should().Be(1);
        await superseded.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_move_refused_for_another_reason_records_a_second_occurrence()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        var third = await rig.AddPoolAsync(ThirdPool);
        await StartRunningAsync(RealVerification());
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        second.Calls.FailCalls(LifecycleTargets.Describe, new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly exports no plugin type 'pool-fixture'."));
        third.Calls.FailCalls(LifecycleTargets.Describe, new PoolCallException(PluginCallCodes.TypeNotFound, "The third pool cannot load 'pool-fixture'."));
        using var superseded = new CancellationTokenSource();

        var run = Convergence().RunAsync(superseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);
        rig.Assignments.Assign(FixtureTypeId, ThirdPool);
        convergenceTime.Advance(RetryDelay);
        await convergenceTime.TimerWithDue(RetryDelay * 2).WaitAsync(HangGuard);

        var occurrence = InstanceOccurrences().Should().ContainSingle().Subject;
        occurrence.Count.Should().Be(2);
        occurrence.LatestReason.Should().Contain("third pool");
        await superseded.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    private sealed class SwitchedPaths(IPluginAssemblyPaths real) : IPluginAssemblyPaths
    {
        public bool Refuse { get; set; }

        public PluginAssemblyPathSelection Resolve(string pluginTypeId) =>
            Refuse
                ? new PluginAssemblyPathSelection.Refused(
                    new Reeve.Application.Versioning.PluginEntry.Refused(
                        Reeve.Application.Versioning.PluginEntryRefusal.SdkIncompatible,
                        RequiredSdkVersion: null,
                        Verdict: Reeve.PluginPackaging.SdkCompatibility.Judge(Reeve.Application.Versioning.LoadedSdkVersion.Current, null)),
                    InstalledVersion)
                : real.Resolve(pluginTypeId);

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => real.ReadPinnedInstalledVersion(pluginTypeId);
    }

    private sealed class SwitchedTypes(IPooledPluginTypes real) : IPooledPluginTypes
    {
        public bool Refuse { get; set; }

        public PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath) =>
            Refuse
                ? new PooledTypeSelection.Refused("sdk_too_old", "the plugin needs a newer SDK", RepeatsOnBoot: true)
                : real.FactoryAt(pluginTypeId, assemblyPath);
    }

    private async Task AwaitThreeWalksAsync(CancellationTokenSource superseded)
    {
        var run = Convergence().RunAsync(superseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay);
        await convergenceTime.TimerWithDue(RetryDelay * 2).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay * 2);
        await convergenceTime.TimerWithDue(RetryDelay * 4).WaitAsync(HangGuard);
        InstanceOccurrences().Should().ContainSingle().Which.Count.Should().Be(1);
        await superseded.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_move_refused_at_the_entry_across_three_walks_records_one_occurrence()
    {
        await rig.AddPoolAsync(SecondPool);
        var paths = new SwitchedPaths(new InstalledAssemblyPaths(
            Options.Create(new PluginsOptions { PluginsDirectory = _root }), InstallRecordScopes(),
            Reeve.Application.Versioning.HostRuntimeVersion.Current, Microsoft.Extensions.Logging.Abstractions.NullLogger<InstalledAssemblyPaths>.Instance));
        AssemblyPathsOverride = paths;
        await StartRunningAsync(RealVerification());
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        paths.Refuse = true;
        using var superseded = new CancellationTokenSource();

        await AwaitThreeWalksAsync(superseded);
    }

    [Fact]
    public async Task A_move_refused_by_the_type_selection_across_three_walks_records_one_occurrence()
    {
        await rig.AddPoolAsync(SecondPool);
        SwitchedTypes? switched = null;
        await StartRunningAsync(RealVerification(), types => switched = new SwitchedTypes(types));
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        switched!.Refuse = true;
        using var superseded = new CancellationTokenSource();

        await AwaitThreeWalksAsync(superseded);
    }

    private List<FaultOccurrences> InstanceOccurrences() =>
        _records.Occurrences.ForType(FixtureTypeId).Where(occurrence => occurrence.Key.Subject is FaultSubject.Instance).ToList();

    [Fact]
    public async Task An_instance_whose_assigned_pool_has_no_replica_keeps_running_where_it_is_across_three_walks_records_one_occurrence_and_moves_once_the_pool_is_published()
    {
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay);
        await convergenceTime.TimerWithDue(RetryDelay * 2).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay * 2);
        await convergenceTime.TimerWithDue(RetryDelay * 4).WaitAsync(HangGuard);

        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(waits, "neither the judgement nor the start waited for the pool");
        manager!.IsInstanceRunning(_instanceId).Should().BeTrue("the old copy was not stopped for a target that is not connected");
        PoolOfRunning().Should().Be(PoolIds.Default);
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(0);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(_instanceId);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        InstanceOccurrences().Should().ContainSingle().Which.Count.Should().Be(1);
        convergence.RefusalOf(_instanceId, "ghost").Should().Contain("the pool 'ghost'").And.Contain("not connected");
        log.At(LogLevel.Warning).Should().Contain(line =>
            line.Contains(FixtureTypeId) && line.Contains(_instanceId.ToString()) && line.Contains("'default'") && line.Contains("'ghost'")
            && line.Contains("ended with a failure") && line.Contains("not connected"));

        var ghost = await rig.AddPoolAsync("ghost");
        convergenceTime.Advance(RetryDelay * 4);
        await run.WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be("ghost");
        rig.Bindings.InstancesBoundTo(ghost.ReplicaId).Should().Equal(_instanceId);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
        convergence.RefusalOf(_instanceId, "ghost").Should().BeNull();
    }

    [Fact]
    public async Task A_second_stretch_of_the_same_refusal_after_the_move_completed_records_its_own_occurrence()
    {
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        using var firstSuperseded = new CancellationTokenSource();
        var firstRun = Convergence().RunAsync(firstSuperseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay);
        await convergenceTime.TimerWithDue(RetryDelay * 2).WaitAsync(HangGuard);
        convergenceTime.Advance(RetryDelay * 2);
        await convergenceTime.TimerWithDue(RetryDelay * 4).WaitAsync(HangGuard);
        InstanceOccurrences().Should().ContainSingle().Which.Count.Should().Be(1);
        var ghost = await rig.AddPoolAsync("ghost");
        convergenceTime.Advance(RetryDelay * 4);
        await firstRun.WaitAsync(HangGuard);
        PoolOfRunning().Should().Be("ghost");
        rig.Assignments.Assign(FixtureTypeId, PoolIds.Default);
        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);
        PoolOfRunning().Should().Be(PoolIds.Default);
        await ghost.LoseAsync();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        using var secondSuperseded = new CancellationTokenSource();

        var secondRun = Convergence().RunAsync(secondSuperseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);

        manager!.IsInstanceRunning(_instanceId).Should().BeTrue();
        InstanceOccurrences().Should().ContainSingle().Which.Count.Should().Be(2);
        await secondSuperseded.CancelAsync();
        await secondRun.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Assigning_the_type_back_while_the_move_is_refused_ends_the_stretch_of_the_refusal()
    {
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();
        var run = convergence.RunAsync(superseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);
        InstanceOccurrences().Should().ContainSingle().Which.Count.Should().Be(1);
        rig.Assignments.Assign(FixtureTypeId, PoolIds.Default);
        convergenceTime.Advance(RetryDelay);
        await run.WaitAsync(HangGuard);

        rig.Assignments.Assign(FixtureTypeId, "ghost");
        using var secondSuperseded = new CancellationTokenSource();
        var secondRun = convergence.RunAsync(secondSuperseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);

        InstanceOccurrences().Should().ContainSingle().Which.Count.Should().Be(2);
        await secondSuperseded.CancelAsync();
        await secondRun.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_move_whose_target_session_ends_during_the_verification_keeps_the_old_copy_running_and_stops_nothing()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync(RealVerification());
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        second.Calls.FailCalls(LifecycleTargets.Describe, new PoolCallException(PoolCallCodes.SessionEnded, "The session ended."));
        using var superseded = new CancellationTokenSource();

        var run = Convergence().RunAsync(superseded.Token);
        await Task.WhenAny(convergenceTime.TimerWithDue(RetryDelay), run).WaitAsync(HangGuard);

        manager!.IsInstanceRunning(_instanceId).Should().BeTrue("the old copy was not stopped for a target whose session ended");
        PoolOfRunning().Should().Be(PoolIds.Default);
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(0);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        await superseded.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_operators_reload_of_an_instance_whose_assigned_pool_has_no_replica_still_stops_the_old_copy_and_faults_with_the_pool_cause()
    {
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, "ghost");

        await manager!.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse("an operator's reload keeps its road");
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning).And.Contain("the pool 'ghost'");
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], "a start that met no pool counts no failure towards the back-off");
    }

    [Fact]
    public async Task An_instance_whose_assigned_pool_is_published_but_overruns_the_describe_in_the_judgement_and_in_the_start_is_stopped_and_faulted_with_a_reason_that_is_not_the_pool_cause_and_the_failure_is_counted_and_the_move_logs_one_warning_naming_both_pools()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync(RealVerification());
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        second.Calls.FailCalls(LifecycleTargets.Describe, new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call overran."));

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);

        manager!.IsInstanceRunning(_instanceId).Should().BeFalse("the old copy stopped and the start did not succeed");
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        second.Calls.CountOf(LifecycleTargets.Describe).Should().Be(2, "the judgement describes once and the start describes again");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        var reason = manager.GetHealthSnapshot(_instanceId).FaultedReason;
        reason.Should().Contain(FixtureTypeId).And.NotContain(PluginCallCodes.PoolNotRunning);
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], "the first retry of a failed start is due at once");
        _records.MarkBootFinished();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty("the failure of the start was counted and the back-off is not due");
        log.At(LogLevel.Warning).Should().ContainSingle().Which
            .Should().Contain(FixtureTypeId).And.Contain(_instanceId.ToString()).And.Contain("'default'").And.Contain("'second'");
    }

    [Fact]
    public async Task Interleaving_a_start_that_bound_in_default_and_publishes_after_the_assignment_moved_requests_the_move_itself_and_the_instance_ends_in_the_second_pool()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types());
        var hold = rig.Calls.HoldCalls(LifecycleTargets.Start);
        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
        rig.Assignments.Assign(FixtureTypeId, SecondPool);

        hold.Release();
        RequireOk(await start.WaitAsync(HangGuard));
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(SecondPool);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interleaving_a_start_that_published_before_the_walk_while_its_own_check_is_pending_is_moved_once_with_either_the_walk_or_the_check_requesting_first(
        bool checkRequestsFirst)
    {
        var second = await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types());
        var startHold = rig.Calls.HoldCalls(LifecycleTargets.Start);
        var checkHold = rig.Assignments.HoldNextRead(FixtureTypeId, () => manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        var start = checkHold.Start();
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
        checkHold.Arm();
        startHold.Release();
        await checkHold.Reached;
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        Running.Misplaced().Should().ContainSingle("the start published and its own check has not read the assignment yet");
        var judging = rig.Verifications.HoldNextVerificationIn(SecondPool);

        Task walk;
        if (checkRequestsFirst)
        {
            checkHold.Release();
            await judging.Reached;
            walk = Convergence().RunAsync(CancellationToken.None);
        }
        else
        {
            walk = Convergence().RunAsync(CancellationToken.None);
            checkHold.Release();
            await judging.Reached;
        }

        judging.Release();
        RequireOk(await start.WaitAsync(HangGuard));
        await walk.WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(SecondPool);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1, "one move, whichever request came first");
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        Running.Misplaced().Should().BeEmpty();
    }

    [Fact]
    public async Task Interleaving_two_walks_of_two_generations_with_the_first_superseded_leaves_the_instance_in_the_pool_of_the_last_assignment()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        var third = await rig.AddPoolAsync(ThirdPool);
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        var judging = rig.Verifications.HoldNextVerificationIn(SecondPool);
        using var firstSuperseded = new CancellationTokenSource();
        var first = Convergence().RunAsync(firstSuperseded.Token);
        await judging.Reached;

        rig.Assignments.Assign(FixtureTypeId, ThirdPool);
        await firstSuperseded.CancelAsync();
        await first.WaitAsync(HangGuard);
        var secondRun = Convergence().RunAsync(CancellationToken.None);
        judging.Release();
        await secondRun.WaitAsync(HangGuard);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(ThirdPool);
        rig.Bindings.InstancesBoundTo(third.ReplicaId).Should().Equal(_instanceId);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0, "the instance never bound in the pool of the superseded assignment");
        third.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        Running.Misplaced().Should().BeEmpty();
    }

    [Fact]
    public async Task The_running_pools_answer_the_pool_each_running_instance_was_started_in_and_nothing_for_a_stopped_one()
    {
        await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync();
        Running.RunningPools().Should().Equal(new Dictionary<Guid, string> { [_instanceId] = PoolIds.Default });

        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);
        Running.RunningPools().Should().Equal(new Dictionary<Guid, string> { [_instanceId] = SecondPool });

        await manager!.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        Running.RunningPools().Should().BeEmpty();
    }

    private PooledPartsRegistrar RegistrarOf(PluginPartsDescriptor parts)
    {
        var owner = partsRig.Owner(
            FixtureTypeId, Path.Combine(_root, "repo", InstalledVersion, "PluginForPool.dll"), InstalledVersion, parts);
        return new PooledPartsRegistrar(
            partsRig.Paths, TestTypeRegistry.Create(), partsRig.Blocks, partsRig.TriggerTypes, partsRig.Reloader, partsRig.Ledger, partsRig.Records,
            new SafeModeState(false, null), InertTriggerServices.Create(), rig.Assignments, partsRig.AlertSubscribers, partsRig.Gate, partsRig.Log, [owner]);
    }

    private IRunningPluginPools Running => manager!;

    private string? PoolOfRunning() => ((PooledPlugin)manager!.GetLoadedPlugin(_instanceId)!).PoolId;

    private async Task StartAsync()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types(), poolHostRule: rule);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    private async Task StartRunningAsync(IPooledTypeVerification? verification = null, Func<IPooledPluginTypes, IPooledPluginTypes>? wrap = null)
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: wrap is null ? Types(verification) : wrap(Types(verification)), poolHostRule: rule);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(PoolIds.Default);
    }

    private PooledPluginTypes Types(IPooledTypeVerification? verification = null, PoolEgressAccess? egress = null) =>
        PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: verification ?? rig.Verifications, offers: rig.Offers,
            egress: egress);

    private PooledTypeVerification RealVerification() =>
        new(
            TimeProvider.System, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Offers, () => _records,
            new ServiceCollection().AddSingleton(_audit).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), verificationLog);

    private PluginPoolAssignmentConvergence Convergence()
    {
        _records.MarkBootFinished();
        return new(new NoMisplacedScopes(), manager!, _records, new SafeModeState(false, null), Options.Create(new PluginsOptions()), convergenceTime, log, _lifetime, manager!);
    }

    private sealed class NoMisplacedScopes : IMisplacedScopes
    {
        public Task<int> EndMisplacedAsync(CancellationToken cancellationToken) => Task.FromResult(0);
    }
}
