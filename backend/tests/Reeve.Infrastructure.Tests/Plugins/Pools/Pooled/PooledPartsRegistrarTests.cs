using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPartsRegistrarTests : IDisposable
{
    private const string EchoId = "pool-fixture.echo";
    private const string SuspendingId = "pool-fixture.suspending";

    private readonly PooledPartsRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task A_pooled_owner_registers_its_blocks_from_the_declaration()
    {
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.Blocks.OwnerOf(EchoId).Should().Be(PooledPartsRig.FixtureTypeId);
    }

    [Fact]
    public async Task The_ledger_and_the_block_outcome_of_a_pooled_owner_carry_the_installed_version()
    {
        var owner = rig.Owner(version: "4.2.0", parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live("4.2.0"));
        var parts = rig.Ledger.RegisteredPartsOf(PooledPartsRig.FixtureTypeId)!;
        parts.TryGetVersion(PluginPartKinds.WorkflowBlocks, out var version).Should().BeTrue();
        version.Should().Be("4.2.0");
    }

    [Fact]
    public async Task A_pooled_block_that_controls_flow_is_refused_alone_with_the_reason()
    {
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), PooledPartsRig.FixtureBlock(SuspendingId)));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find(SuspendingId).Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, [SuspendingId]));
        rig.BlockLogCapture.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain(SuspendingId).And.Contain("CanSuspend");
    }

    [Fact]
    public async Task A_block_with_a_refused_shape_is_refused_alone()
    {
        var unregistered = PooledPartsRig.FixtureBlock(EchoId) with
        {
            BlockTypeId = "pool-fixture.unregistered",
            Inputs = [PooledPartsRig.FixtureBlock(EchoId).Inputs[0] with { Type = "Gadget" }],
        };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), unregistered));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("pool-fixture.unregistered").Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["pool-fixture.unregistered"]));
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("pool-fixture.unregistered").And.Contain(PooledPartsRig.FixtureTypeId);
    }

    [Fact]
    public async Task A_port_type_text_the_parser_rejects_is_refused_alone()
    {
        var broken = PooledPartsRig.FixtureBlock(EchoId) with
        {
            BlockTypeId = "pool-fixture.broken",
            Inputs = [PooledPartsRig.FixtureBlock(EchoId).Inputs[0] with { Type = "Collection<" }],
        };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), broken));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("pool-fixture.broken").Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["pool-fixture.broken"]));
    }

    [Fact]
    public async Task A_pooled_block_with_an_input_and_an_output_of_one_name_is_refused_alone_naming_the_port()
    {
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var shared = echo with { BlockTypeId = "pool-fixture.shared", Outputs = [echo.Outputs[0] with { Name = "Text" }] };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(echo, shared));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("pool-fixture.shared").Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["pool-fixture.shared"]));
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("pool-fixture.shared").And.Contain("'Text'");
    }

    public static TheoryData<string, PluginAssemblyPathSelection, string> UnusableSelections => new()
    {
        { "refused", new PluginAssemblyPathSelection.Refused(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest), null), "refused" },
        { "missing", new PluginAssemblyPathSelection.Missing(false), "no installed assembly" },
        { "another file", new PluginAssemblyPathSelection.Resolved(Path.Combine(Path.GetTempPath(), "another", "PluginForPool.dll"), null, false), "another installed assembly" },
    };

    [Theory]
    [MemberData(nameof(UnusableSelections))]
    public async Task An_owner_whose_installed_assembly_is_refused_missing_or_another_file_gets_no_blocks(
        string _, PluginAssemblyPathSelection selection, string outcomeText)
    {
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        rig.Paths.Select(owner.PluginTypeId, selection);

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.GetAll().Should().BeEmpty();
        rig.Log.At(LogLevel.Error).Should().Contain(line =>
            line.Contains(PooledPartsRig.FixtureTypeId) && line.Contains(outcomeText));
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Result.Should().Be(PartSwapResult.NotSwapped);
    }

    [Fact]
    public async Task Boot_registers_the_owners_without_a_pool()
    {
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var other = rig.Owner("pool-other", PooledPartsRig.BlocksOnlyPath, parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId) with { BlockTypeId = "pool-other.echo" }));

        await rig.Registrar([owner, other]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.OwnerOf(EchoId).Should().Be(PooledPartsRig.FixtureTypeId);
        rig.Blocks.OwnerOf("pool-other.echo").Should().Be("pool-other");
        rig.Replicas.TryGetLocal(PoolIds.Default).Should().BeNull("no replica was ever published");
    }

    [Fact]
    public async Task Safe_mode_registers_nothing()
    {
        var owner = rig.Owner(parts: new PluginPartsDescriptor([PooledPartsRig.FixtureBlock(EchoId)], [Trigger("pool-fixture.one")], []));

        await rig.Registrar([owner], safeMode: true).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.GetAll().Should().BeEmpty();
        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().BeNull();
    }

    [Fact]
    public async Task A_block_refused_for_a_shared_port_name_cuts_the_declared_ids_and_names()
    {
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var longText = new string('x', PoolCallLimits.MaxErrorMessageLength * 2);
        var port = "Port" + longText;
        var shared = echo with
        {
            BlockTypeId = "shared-" + longText,
            Inputs = [echo.Inputs[0] with { Name = port }],
            Outputs = [echo.Outputs[0] with { Name = port }],
        };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(echo, shared));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().NotContain(longText);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Refused.Should().ContainSingle()
            .Which.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task A_flow_control_block_with_an_over_long_id_is_refused_alone_and_no_uncut_id_reaches_the_registry()
    {
        var longText = new string('z', PoolCallLimits.MaxErrorMessageLength * 2);
        var suspending = PooledPartsRig.FixtureBlock(SuspendingId) with { BlockTypeId = "suspending-" + longText };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), suspending));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find(suspending.BlockTypeId).Should().BeNull();
        rig.BlockLogCapture.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Log.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Refused.Should().ContainSingle()
            .Which.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task A_block_with_a_missing_text_in_a_declared_list_is_refused_alone_and_the_others_register()
    {
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var gappy = echo with { BlockTypeId = "gappy", Inputs = [echo.Inputs[0] with { AllowedValues = ["a", null!] }] };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(echo, gappy));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("gappy").Should().BeNull();
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("missing");
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["gappy"]));
    }

    [Fact]
    public async Task A_block_with_an_over_long_port_name_is_refused_alone_and_no_uncut_name_is_logged_or_stored()
    {
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var longText = new string('p', PoolCallLimits.MaxErrorMessageLength * 2);
        var wide = echo with { BlockTypeId = "wide", Inputs = [echo.Inputs[0] with { Name = "In" + longText }] };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(echo, wide));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find("wide").Should().BeNull();
        rig.BlockLogCapture.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Log.At(LogLevel.Error).Should().NotContain(line => line.Contains(longText));
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["wide"]));
    }

    [Fact]
    public async Task A_block_refused_for_its_shape_cuts_the_declared_text_in_the_log_and_the_stored_reason()
    {
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        var longText = new string('y', PoolCallLimits.MaxErrorMessageLength * 2);
        var broken = echo with
        {
            BlockTypeId = "broken-" + longText,
            Inputs = [echo.Inputs[0] with { Name = "Port" + longText, Type = "Gadget" + longText }],
        };
        var owner = rig.Owner(parts: PooledPartsRig.Parts(echo, broken));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().NotContain(longText);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Refused.Should().ContainSingle().Which.Should().NotContain(longText);
    }

    [Fact]
    public async Task A_pooled_owner_registers_its_trigger_types_from_the_declaration_and_asks_for_a_sync()
    {
        var owner = rig.Owner(parts: TriggerParts(Trigger("pool-fixture.one"), Trigger("pool-fixture.two")));
        using var sync = rig.Reloader.SubscribeSyncRequests();

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeOfType<PooledTriggerFactory>().Which.Owner.Should().Be(owner);
        rig.TriggerTypes.Find("pool-fixture.two").Should().BeOfType<PooledTriggerFactory>();
        sync.TryTake().Should().BeTrue("the arms of the new types do not wait for the backstop");
        rig.Reloader.DrainTypeRestarts(_ => true).Should().BeEquivalentTo("pool-fixture.one", "pool-fixture.two");
    }

    [Fact]
    public async Task A_refused_trigger_id_is_logged_and_the_owner_s_other_types_are_registered()
    {
        var builtIn = new TakenTriggerFactory("pool-fixture.taken");
        rig.TriggerTypes.Register(builtIn);
        var owner = rig.Owner(parts: TriggerParts(Trigger("pool-fixture.taken"), Trigger("pool-fixture.free")));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.TriggerTypes.Find("pool-fixture.taken").Should().BeSameAs(builtIn);
        rig.TriggerTypes.Find("pool-fixture.free").Should().BeOfType<PooledTriggerFactory>();
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("pool-fixture.taken").And.Contain("belongs to a built-in trigger");
        rig.Reloader.DrainTypeRestarts(_ => true).Should().Equal("pool-fixture.free");
    }

    [Fact]
    public async Task A_refused_block_shape_leaves_the_other_blocks_and_the_triggers_registered()
    {
        var unregistered = PooledPartsRig.FixtureBlock(EchoId) with
        {
            BlockTypeId = "pool-fixture.unregistered",
            Inputs = [PooledPartsRig.FixtureBlock(EchoId).Inputs[0] with { Type = "Gadget" }],
        };
        var owner = rig.Owner(parts: new PluginPartsDescriptor([PooledPartsRig.FixtureBlock(EchoId), unregistered], [Trigger("pool-fixture.one")], []));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["pool-fixture.unregistered"]));
        rig.TriggerTypes.Find("pool-fixture.one").Should().BeOfType<PooledTriggerFactory>();
    }

    [Fact]
    public void An_update_restarts_the_declared_trigger_ids_and_removes_the_ones_it_dropped()
    {
        var owner = rig.Owner(parts: TriggerParts(Trigger("pool-fixture.one"), Trigger("pool-fixture.two")));
        var registrar = rig.Registrar();
        Complete(registrar, owner);
        rig.Reloader.DrainTypeRestarts(_ => true);
        using var sync = rig.Reloader.SubscribeSyncRequests();
        var update = rig.Owner(version: "3.0.0", parts: TriggerParts(Trigger("pool-fixture.two"), Trigger("pool-fixture.three")));

        Complete(registrar, update);

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        rig.TriggerTypes.Find("pool-fixture.two").Should().BeOfType<PooledTriggerFactory>();
        rig.TriggerTypes.Find("pool-fixture.three").Should().BeOfType<PooledTriggerFactory>();
        rig.Reloader.DrainTypeRestarts(_ => true).Should().BeEquivalentTo("pool-fixture.two", "pool-fixture.three");
        sync.TryTake().Should().BeTrue();
    }

    [Fact]
    public void A_refused_owner_loses_its_trigger_types()
    {
        var owner = rig.Owner(parts: TriggerParts(Trigger("pool-fixture.one")));
        var registrar = rig.Registrar();
        Complete(registrar, owner);
        rig.Reloader.DrainTypeRestarts(_ => true);
        using var sync = rig.Reloader.SubscribeSyncRequests();
        rig.Paths.Select(owner.PluginTypeId, new PluginAssemblyPathSelection.Missing(false));

        Complete(registrar, owner with { Version = "3.0.0" });

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        sync.TryTake().Should().BeTrue("the arms of the removed type stop at the next sync");
        rig.Reloader.DrainTypeRestarts(_ => true).Should().BeEmpty();
    }

    [Fact]
    public void A_failed_prepare_leaves_the_previous_owner_current()
    {
        var registrar = rig.Registrar();
        var first = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var second = rig.Owner(version: "3.0.0", parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var prepared = registrar.Prepare(first, first.Version);
        prepared.Blocks!.Complete([], null, registrar.CommitMakingCurrent(first, RegistryCommits.Immediate));

        _ = registrar.Prepare(second, second.Version);

        registrar.CurrentOf(PooledPartsRig.FixtureTypeId).Should().BeSameAs(first);
        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>().Which.Owner.Should().BeSameAs(first);
    }

    [Fact]
    public void A_committed_prepare_makes_the_new_owner_current()
    {
        var registrar = rig.Registrar();
        var first = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var second = rig.Owner(version: "3.0.0", parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        registrar.Prepare(first, first.Version).Blocks!.Complete([], null, registrar.CommitMakingCurrent(first, RegistryCommits.Immediate));

        registrar.Prepare(second, second.Version).Blocks!.Complete([], null, registrar.CommitMakingCurrent(second, RegistryCommits.Immediate));

        registrar.CurrentOf(PooledPartsRig.FixtureTypeId).Should().BeSameAs(second);
        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>().Which.Owner.Should().BeSameAs(second);
    }

    [Fact]
    public async Task A_forgotten_type_has_no_current_owner()
    {
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var registrar = rig.Registrar([owner]);
        await registrar.RegisterBootAsync(CancellationToken.None);

        Uninstall(registrar);

        registrar.CurrentOf(PooledPartsRig.FixtureTypeId).Should().BeNull();
    }

    [Fact]
    public async Task A_refusal_in_a_pool_the_type_is_not_assigned_to_leaves_its_blocks_trigger_types_and_alert_subscribers_registered()
    {
        var parts = new PluginPartsDescriptor([PooledPartsRig.FixtureBlock(EchoId)], [Trigger("pool-fixture.one")], [new AlertSubscriberDescriptor("Fixture.Alerts.One")]);
        var owner = rig.Owner(parts: parts);
        rig.Assignments.Assign(PooledPartsRig.FixtureTypeId, "assigned");
        var registrar = rig.Registrar([owner]);
        await registrar.RegisterBootAsync(CancellationToken.None);

        registrar.Withdraw(Refusal(owner, PoolIds.Default));
        await registrar.Withdrawn(PooledPartsRig.FixtureTypeId).GuardedAsync("the withdrawal, which is none");

        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>();
        rig.TriggerTypes.Find("pool-fixture.one").Should().BeOfType<PooledTriggerFactory>();
        rig.AlertSubscribers.Replacements.Should().ContainSingle().Which.Types.Should().ContainSingle();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version));
    }

    [Fact]
    public async Task A_refusal_in_the_assigned_pool_withdraws_the_blocks_trigger_types_and_alert_subscribers()
    {
        var parts = new PluginPartsDescriptor([PooledPartsRig.FixtureBlock(EchoId)], [Trigger("pool-fixture.one")], [new AlertSubscriberDescriptor("Fixture.Alerts.One")]);
        var owner = rig.Owner(parts: parts);
        rig.Assignments.Assign(PooledPartsRig.FixtureTypeId, "assigned");
        var registrar = rig.Registrar([owner]);
        await registrar.RegisterBootAsync(CancellationToken.None);

        registrar.Withdraw(Refusal(owner, "assigned"));
        await registrar.Withdrawn(PooledPartsRig.FixtureTypeId).GuardedAsync("the withdrawal");

        rig.Blocks.Find(EchoId).Should().BeNull();
        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        rig.AlertSubscribers.Replacements.Last().Types.Should().BeEmpty();
    }

    [Fact]
    public async Task A_withdrawn_type_keeps_its_declared_trigger_owner_and_so_its_host_lane_while_the_registry_loses_it()
    {
        var owner = rig.Owner(parts: TriggerParts(Trigger("pool-fixture.one")));
        rig.Assignments.Assign(PooledPartsRig.FixtureTypeId, "assigned");
        var registrar = rig.Registrar([owner]);
        await registrar.RegisterBootAsync(CancellationToken.None);
        var lanes = TestTriggerSync.Lanes(
            FixedPoolHostRule.Never().SingleCopyHeldHere("assigned"), rig.Assignments, registrar.DeclaredTriggerOwnerOf, clustered: true);
        lanes.LaneOf("pool-fixture.one").Should().Be(TriggerLane.Host);

        registrar.Withdraw(Refusal(owner, "assigned"));
        await registrar.Withdrawn(PooledPartsRig.FixtureTypeId).GuardedAsync("the withdrawal");

        rig.TriggerTypes.Find("pool-fixture.one").Should().BeNull();
        registrar.DeclaredTriggerOwnerOf("pool-fixture.one").Should().Be(PooledPartsRig.FixtureTypeId);
        lanes.LaneOf("pool-fixture.one").Should().Be(TriggerLane.Host);
    }

    [Fact]
    public async Task An_uninstalled_type_has_no_declared_trigger_owner_and_its_trigger_types_lie_in_the_leader_lane()
    {
        var owner = rig.Owner(parts: TriggerParts(Trigger("pool-fixture.one")));
        rig.Assignments.Assign(PooledPartsRig.FixtureTypeId, "assigned");
        var registrar = rig.Registrar([owner]);
        await registrar.RegisterBootAsync(CancellationToken.None);

        Uninstall(registrar);

        registrar.DeclaredTriggerOwnerOf("pool-fixture.one").Should().BeNull();
        registrar.DeclaredTriggerOwnerOf("pool-fixture.other").Should().BeNull();
    }

    private static PooledTypeRefusal Refusal(PooledPartsOwner owner, string poolId) =>
        new(poolId, owner.PluginTypeId, owner.Version, owner.AssemblyPath, PluginCallCodes.DeclarationMismatch, "The plugin does not match its manifest at factory.displayName.");

    private static TriggerTypeDescriptor Trigger(string triggerTypeId) => PooledTriggerFactoryTests.Descriptor(triggerTypeId);

    private static PluginPartsDescriptor TriggerParts(params TriggerTypeDescriptor[] triggers) => new([], triggers, []);

    private static void Complete(PooledPartsRegistrar registrar, PooledPartsOwner owner)
    {
        var prepared = registrar.Prepare(owner, owner.Version);
        _ = prepared.Triggers?.Complete([], null, RegistryCommits.Immediate);
    }

    private sealed class TakenTriggerFactory(string id) : ITriggerPluginFactory
    {
        public string TriggerTypeId { get; } = id;

        public string DisplayName => TriggerTypeId;

        public string Description => string.Empty;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => throw new NotSupportedException();
    }

    private void Uninstall(PooledPartsRegistrar registrar)
    {
        rig.Release(new RecordingScopes(), registrar, new RecordingLog<PooledTypeRelease>())
            .Release(PooledPartsRig.FixtureTypeId);
        rig.Records.ForgetPartSwaps(PooledPartsRig.FixtureTypeId);
    }
}
