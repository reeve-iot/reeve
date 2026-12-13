using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPartsHotInstallTests : IDisposable
{
    private const string BlocksOnlyId = "blocks-only";
    private const string TriggerOnlyId = "trigger-only";
    private const string FixtureTriggerId = "fixture.trigger";
    private const string Counting = "blocks-only.counting";
    private const string Naming = "blocks-only.naming";
    private const string Target = "3.1.0";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PooledPartsRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task A_first_install_of_a_pooled_owner_swaps_its_declared_blocks_in()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Registrar());
        rig.Blocks.OwnedBy(BlocksOnlyId).Should().BeEmpty();

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        outcome.Blocks.Should().NotBeNull();
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        rig.Blocks.Find(Counting).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.Blocks.Find(Naming).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.Blocks.OwnerOf(Counting).Should().Be(BlocksOnlyId);
    }

    [Fact]
    public async Task A_hot_install_makes_the_verification_forget_the_type()
    {
        var directory = Stage(BlocksOnlyId);
        var verification = NSubstitute.Substitute.For<IPooledTypeVerification>();
        var native = rig.NativeRegistrar(rig.Registrar(), verification);

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        verification.Received(1).Forget(BlocksOnlyId);
    }

    [Fact]
    public async Task A_block_only_pooled_type_is_instanceless_and_its_registration_answers_ok()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        outcome.Instanceless.Should().BeTrue();
        rig.Plugins.IsInstanceless(BlocksOnlyId).Should().BeTrue();
        completed.Result.Should().Be(new CallResult.Ok(Target));
    }

    [Fact]
    public async Task An_update_with_a_changed_shape_replaces_the_blocks_and_does_not_ask_for_a_restart()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        var before = rig.Blocks.Find(Counting)!;
        Restage(directory, BlocksOnlyId, "2.1.0", descriptor => WithCountingInput(descriptor, "String"));

        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live("2.1.0"));
        rig.Blocks.Find(Counting).Should().NotBeSameAs(before);
        rig.Blocks.Find(Counting)!.Inputs.Single().Type.Should().Be(PortValueType.String);
    }

    [Fact]
    public async Task An_update_with_a_refused_block_drops_that_block_and_keeps_the_others()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.Blocks.Find(Counting).Should().NotBeNull();
        Restage(directory, BlocksOnlyId, "2.1.0", descriptor => WithCountingInput(descriptor, "NotAType"));

        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live("2.1.0", [Counting]));
        rig.Blocks.Find(Counting).Should().BeNull();
        rig.Blocks.Find(Naming).Should().BeOfType<PooledWorkflowBlockFactory>();
    }

    [Fact]
    public async Task An_update_whose_assembly_is_refused_removes_the_previous_blocks_and_records_the_refusal()
    {
        var directory = Stage(BlocksOnlyId);
        var native = rig.NativeRegistrar(rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.Blocks.OwnedBy(BlocksOnlyId).Should().NotBeEmpty();
        rig.Paths.Select(BlocksOnlyId, new PluginAssemblyPathSelection.Missing(false));

        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        completed.BlocksOutcome.Version.Should().Be("2.1.0");
        rig.Blocks.OwnedBy(BlocksOnlyId).Should().BeEmpty();
        rig.Blocks.Find(Counting).Should().BeNull();
    }

    [Fact]
    public async Task A_hot_install_of_a_pooled_owner_swaps_its_blocks_live()
    {
        var directory = Stage("lazy-dependency", "PluginWithLazyDependency", "PluginWithLazyDependency.dll");
        var native = rig.NativeRegistrar(rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
    }

    [Fact]
    public async Task An_update_to_an_assembly_without_block_registrations_removes_the_old_blocks_live()
    {
        const string typeId = "discovery-matcher-fixture";
        var blocksDirectory = Stage(typeId);
        var native = rig.NativeRegistrar(rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(blocksDirectory, "1.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.Blocks.OwnedBy(typeId).Should().NotBeEmpty();

        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, "2.0.0", false));
        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, "2.0.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live("2.0.0"));
        rig.Blocks.OwnedBy(typeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pooled_type_without_block_registrations_that_owns_no_blocks_gets_no_swap()
    {
        const string typeId = "discovery-matcher-fixture";
        var registrar = rig.Registrar();
        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, Target, false));
        var native = rig.NativeRegistrar(registrar);

        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, Target, CancellationToken.None);

        outcome.Blocks.Should().BeNull();
    }

    [Fact]
    public async Task A_hot_install_of_a_pooled_owner_with_triggers_and_no_block_or_subscriber_registers_them_when_its_commit_runs()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Registrar());
        using var sync = rig.Reloader.SubscribeSyncRequests();

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);

        outcome.Blocks.Should().BeNull();
        outcome.AlertSubscribers.Should().BeNull();
        outcome.SwapsParts.Should().BeTrue();
        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull("the types are written by the install's commit");

        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeOfType<PooledTriggerFactory>();
        completed.Result.Should().Be(new CallResult.Ok(Target));
        sync.TryTake().Should().BeTrue();
        rig.Reloader.DrainTypeRestarts(_ => true).Should().Equal(FixtureTriggerId);
    }

    [Fact]
    public async Task A_superseded_hot_install_registers_no_trigger_type()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Registrar());
        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);

        var completed = await outcome.AfterInstanceCallsAsync([], _ => false);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull();
        rig.Reloader.DrainTypeRestarts(_ => true).Should().BeEmpty();
        completed.Result.Should().Be(new CallResult.NotApplicable());
    }

    [Fact]
    public async Task An_activation_shortfall_registers_no_trigger_type()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Registrar());
        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var failed = new ActivationCall(CallKind.Registration, new FaultSubject.Registration(TriggerOnlyId), new CallResult.Failed("boom", Target));

        _ = await outcome.AfterInstanceCallsAsync([failed], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull();
    }

    [Fact]
    public async Task A_refused_update_with_an_activation_shortfall_keeps_the_installed_trigger_types()
    {
        var directory = Stage(TriggerOnlyId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, "1.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        var installed = rig.TriggerTypes.Find(FixtureTriggerId);
        installed.Should().NotBeNull();
        rig.Paths.Select(TriggerOnlyId, new PluginAssemblyPathSelection.Missing(false));
        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var failed = new ActivationCall(CallKind.Registration, new FaultSubject.Registration(TriggerOnlyId), new CallResult.Failed("boom", Target));

        _ = await outcome.AfterInstanceCallsAsync([failed], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeSameAs(installed);
    }

    [Fact]
    public async Task An_update_to_an_assembly_with_no_part_removes_the_old_trigger_types()
    {
        const string typeId = "discovery-matcher-fixture";
        var directory = Stage(typeId, "PluginWithTrigger", "PluginWithTrigger.dll");
        var native = rig.NativeRegistrar(rig.Registrar());
        await (await native.RegisterFromDirectoryAsync(directory, "1.0.0", CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        rig.TriggerTypes.Find(FixtureTriggerId).Should().NotBeNull();

        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, "2.0.0", false));
        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, "2.0.0", CancellationToken.None);
        await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        rig.TriggerTypes.Find(FixtureTriggerId).Should().BeNull();
    }

    [Fact]
    public async Task A_hot_install_of_a_pooled_owner_swaps_its_described_subscribers_in_when_its_commit_runs()
    {
        const string typeId = "lazy-dependency";
        var directory = Stage(typeId, "PluginWithLazyDependency", "PluginWithLazyDependency.dll");
        var native = rig.NativeRegistrar(rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);

        outcome.AlertSubscribers.Should().NotBeNull();
        rig.AlertSubscribers.Replacements.Should().BeEmpty("the slots are replaced by the install's commit");

        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.AlertSubscribersOutcome.Should().Be(AlertSubscriberSwapOutcome.Live(Target));
        var swapped = rig.AlertSubscribers.Replacements.Should().ContainSingle().Subject.Types;
        swapped.Should().ContainSingle().Which.Should().Match<PluginAlertSubscriberType>(entry =>
            entry.Type == typeof(PooledAlertSubscriber) && entry.Name.EndsWith("LazyDependencyAlertSubscriber") && entry.Pooled!.PluginTypeId == typeId);
    }

    [Fact]
    public async Task An_update_with_no_part_withdraws_the_slots_a_pooled_owner_holds()
    {
        const string typeId = "discovery-matcher-fixture";
        rig.AlertSubscribers.Holding.Add(typeId);
        var plainDirectory = rig.StageInstall("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", typeId);
        var plainPath = Path.GetFullPath(Path.Combine(plainDirectory, "PluginWithDiscoveryMatcher.dll"));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(plainPath, Target, false));
        var native = rig.NativeRegistrar(rig.Registrar());

        var outcome = await native.RegisterFromDirectoryAsync(plainDirectory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        rig.AlertSubscribers.Replacements.Should().ContainSingle().Which.Types.Should().BeEmpty();
        completed.AlertSubscribersOutcome.Should().Be(AlertSubscriberSwapOutcome.Live(Target));
    }

    [Fact]
    public async Task After_a_refused_update_of_the_same_file_the_installed_versions_declaration_still_passes_verification()
    {
        var directory = Stage(BlocksOnlyId);
        var audit = Substitute.For<IAuditWriter>();
        var scopes = new ServiceCollection().AddSingleton(audit).BuildServiceProvider();
        var published = new PublishedReplicasOf();
        var verification = new PooledTypeVerification(
            TimeProvider.System, new PoolCalls(() => published, TestPoolLaunches.Child()), InertFileOffers.Instance, () => rig.Records, scopes.GetRequiredService<IServiceScopeFactory>(), NullLogger<PooledTypeVerification>.Instance);
        var native = rig.NativeRegistrar(rig.Registrar(), verification);
        await (await native.RegisterFromDirectoryAsync(directory, Target, CancellationToken.None)).AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        var installed = ((PooledWorkflowBlockFactory)rig.Blocks.Find(Counting)!).Owner;
        var pool = new DescribingPool(new PluginTypeDescriptor(BlocksOnlyId, installed.Declared.Factory, installed.Declared.Parts));
        var replica = published.Add(pool.Publish());
        Restage(directory, BlocksOnlyId, "2.1.0", descriptor => WithCountingInput(descriptor, "String"));
        var outcome = await native.RegisterFromDirectoryAsync(directory, "2.1.0", CancellationToken.None);
        var failed = new ActivationCall(CallKind.Registration, new FaultSubject.Registration(BlocksOnlyId), new CallResult.Failed("boom", "2.1.0"));
        var completed = await outcome.AfterInstanceCallsAsync([failed], RegistryCommits.Immediate);
        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        var updated = PluginDeclarations.Of(WithCountingInput(
            new PluginTypeDescriptor(BlocksOnlyId, installed.Declared.Factory, installed.Declared.Parts), "String"));
        var hash = await PooledFactories.Hashes.OfAsync(installed.AssemblyPath, CancellationToken.None);

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, new PooledTypeSource(BlocksOnlyId, "2.1.0", installed.AssemblyPath, hash, updated), CancellationToken.None)).WaitAsync(HangGuard);
        var running = ((PooledWorkflowBlockFactory)rig.Blocks.Find(Counting)!).Owner;
        await verification.EnsureAsync(
            replica, new PooledTypeSource(BlocksOnlyId, running.Version, running.AssemblyPath, hash, running.Declared), CancellationToken.None).WaitAsync(HangGuard);

        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        running.Should().BeSameAs(installed);
    }

    private string Stage(string typeId, string fixture = "PluginWithBlocksOnly", string dll = "PluginWithBlocksOnly.dll")
    {
        var directory = rig.StageInstall(fixture, dll, typeId);
        var path = Path.GetFullPath(Path.Combine(directory, dll));
        rig.Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(path, Target, false));
        return directory;
    }

    private static void Restage(string directory, string typeId, string version, Func<PluginTypeDescriptor, PluginTypeDescriptor> adjust) =>
        DeclaredManifests.Write(directory, Path.Combine(directory, DllOf(directory, typeId)), typeId, version, adjust);

    private static PluginTypeDescriptor WithCountingInput(PluginTypeDescriptor descriptor, string type)
    {
        var counting = descriptor.Parts.Blocks.Single(block => block.BlockTypeId == Counting);
        var changed = counting with { Inputs = [counting.Inputs[0] with { Type = type }] };
        return descriptor with { Parts = descriptor.Parts with { Blocks = [changed, .. descriptor.Parts.Blocks.Where(block => block != counting)] } };
    }

    private static string DllOf(string directory, string typeId) =>
        Path.GetFullPath(Path.Combine(directory, typeId == BlocksOnlyId ? "PluginWithBlocksOnly.dll" : "PluginWithLazyDependency.dll"));

    private sealed class DescribingPool(PluginTypeDescriptor answer) : IPoolCaller
    {
        public PoolReplica Publish() =>
            new(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, this, CancellationToken.None);

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            target.Should().Be(LifecycleTargets.Describe);
            return Task.FromResult((TResponse)(object)answer);
        }
    }
}
