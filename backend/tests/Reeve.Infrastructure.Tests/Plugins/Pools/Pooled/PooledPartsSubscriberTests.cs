using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPartsSubscriberTests : IDisposable
{
    private const string One = "Fixture.Alerts.One";
    private const string Two = "Fixture.Alerts.Two";

    private readonly PooledPartsRig rig = new();

    public void Dispose() => rig.Dispose();

    private static PluginPartsDescriptor Subscribers(params string[] names) =>
        new([], [], [.. names.Select(name => new AlertSubscriberDescriptor(name))]);

    private IReadOnlyList<PluginAlertSubscriberType> LastSwapped() => rig.AlertSubscribers.Replacements.Last().Types;

    [Fact]
    public async Task A_pooled_owner_s_declared_subscribers_are_swapped_in_and_the_outcome_is_live()
    {
        var owner = rig.Owner(version: "4.2.0", parts: Subscribers(One, Two));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        var (typeId, entries) = rig.AlertSubscribers.Replacements.Should().ContainSingle().Subject;
        typeId.Should().Be(PooledPartsRig.FixtureTypeId);
        entries.Select(entry => entry.Name).Should().Equal(One, Two);
        entries.Should().OnlyContain(entry => entry.Type == typeof(PooledAlertSubscriber)
            && entry.OwnerPluginTypeId == PooledPartsRig.FixtureTypeId
            && ReferenceEquals(entry.Pooled, owner)
            && entry.RequestedFallback == owner.RequestedFallback);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).AlertSubscribers.Should().Be(AlertSubscriberSwapOutcome.Live("4.2.0"));
        rig.Ledger.RegisteredPartsOf(PooledPartsRig.FixtureTypeId)!.TryGetVersion(PluginPartKinds.AlertSubscribers, out var version).Should().BeTrue();
        version.Should().Be("4.2.0");
    }

    [Fact]
    public async Task An_update_that_drops_a_subscriber_class_withdraws_its_slot()
    {
        var registrar = rig.Registrar();
        var first = registrar.Prepare(rig.Owner(version: "1.0.0", parts: Subscribers(One, Two)), "1.0.0");
        await first.AlertSubscribers!.CompleteAsync([], null, RegistryCommits.Immediate, CancellationToken.None);

        var second = registrar.Prepare(rig.Owner(version: "2.0.0", parts: Subscribers(Two)), "2.0.0");
        await second.AlertSubscribers!.CompleteAsync([], null, RegistryCommits.Immediate, CancellationToken.None);

        LastSwapped().Select(entry => entry.Name).Should().Equal(Two);

        var third = registrar.Prepare(rig.Owner(version: "3.0.0", parts: PooledPartsRig.Parts()), "3.0.0");
        await third.AlertSubscribers!.CompleteAsync([], null, RegistryCommits.Immediate, CancellationToken.None);

        LastSwapped().Should().BeEmpty("the new version declares no subscriber while the old one holds slots");
        rig.Records.Read(PooledPartsRig.FixtureTypeId).AlertSubscribers.Should().Be(AlertSubscriberSwapOutcome.Live("3.0.0"));
    }

    [Fact]
    public void A_pooled_owner_without_declared_subscribers_and_without_slots_gets_no_swap()
    {
        var prepared = rig.Registrar().Prepare(rig.Owner(version: "1.0.0", parts: PooledPartsRig.Parts()), "1.0.0");

        prepared.AlertSubscribers.Should().BeNull();
    }

    [Fact]
    public async Task A_refused_owner_s_slots_are_withdrawn()
    {
        var owner = rig.Owner(parts: Subscribers(One));
        rig.Paths.Select(owner.PluginTypeId, new PluginAssemblyPathSelection.Missing(false));
        rig.AlertSubscribers.Holding.Add(PooledPartsRig.FixtureTypeId);

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        LastSwapped().Should().BeEmpty();
        var outcome = rig.Records.Read(PooledPartsRig.FixtureTypeId).AlertSubscribers!;
        outcome.Result.Should().Be(PartSwapResult.NotSwapped);
        outcome.Version.Should().Be(owner.Version);
        outcome.Reason.Should().Be(rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Reason);
        rig.Log.At(LogLevel.Information).Should().NotContain(line => line.Contains("alert subscribers live"));
    }

    [Fact]
    public async Task A_refused_block_shape_leaves_the_subscribers_registered()
    {
        var unregistered = PooledPartsRig.FixtureBlock("pool-fixture.echo") with
        {
            BlockTypeId = "pool-fixture.unregistered",
            Inputs = [PooledPartsRig.FixtureBlock("pool-fixture.echo").Inputs[0] with { Type = "Gadget" }],
        };
        var owner = rig.Owner(parts: new PluginPartsDescriptor([unregistered], [], [new AlertSubscriberDescriptor(One)]));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(PooledPartsRig.Version, ["pool-fixture.unregistered"]));
        LastSwapped().Select(entry => entry.Name).Should().Equal(One);
    }

    [Fact]
    public async Task A_subscriber_name_that_is_null_or_over_the_bound_refuses_that_subscriber_alone()
    {
        var longName = new string('x', PoolCallLimits.MaxErrorMessageLength + 1);
        var owner = rig.Owner(parts: new PluginPartsDescriptor(
            [], [], [new AlertSubscriberDescriptor("Good"), new AlertSubscriberDescriptor(null!), new AlertSubscriberDescriptor(longName)]));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        LastSwapped().Select(entry => entry.Name).Should().Equal("Good");
        rig.Log.At(LogLevel.Error).Should().HaveCount(2).And.NotContain(line => line.Contains(longName));
    }

    [Fact]
    public async Task A_class_the_declaration_names_twice_is_registered_once()
    {
        var owner = rig.Owner(parts: Subscribers(One, One, Two));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        LastSwapped().Select(entry => entry.Name).Should().Equal(One, Two);
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain(One);
    }
}
