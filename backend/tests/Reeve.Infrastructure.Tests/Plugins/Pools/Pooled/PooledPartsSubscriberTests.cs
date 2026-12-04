using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPartsSubscriberTests : IDisposable
{
    private const string One = "Fixture.Alerts.One";
    private const string Two = "Fixture.Alerts.Two";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PooledPartsRig rig = new(PooledPartsRig.FixtureTypeId);

    public void Dispose() => rig.Dispose();

    private static PluginPartsDescriptor Subscribers(params string[] names) =>
        new([], [], [.. names.Select(name => new AlertSubscriberDescriptor(name))]);

    private IReadOnlyList<PluginAlertSubscriberType> LastSwapped() => rig.AlertSubscribers.Replacements.Last().Types;

    [Fact]
    public async Task A_pooled_owner_s_described_subscribers_are_swapped_in_and_the_outcome_is_live()
    {
        var owner = rig.Owner(version: "4.2.0");
        rig.Types.Parts = (_, _, _) => Task.FromResult(Subscribers(One, Two));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        var (typeId, entries) = rig.AlertSubscribers.Replacements.Should().ContainSingle().Subject;
        typeId.Should().Be(PooledPartsRig.FixtureTypeId);
        entries.Select(entry => entry.Name).Should().Equal(One, Two);
        entries.Should().OnlyContain(entry => entry.Type == typeof(PooledAlertSubscriber)
            && entry.OwnerPluginTypeId == PooledPartsRig.FixtureTypeId
            && ReferenceEquals(entry.Pooled, owner)
            && entry.RequestedFallback == owner.RequestedFallback);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).AlertSubscribers.Should().Be(AlertSubscriberSwapOutcome.Live("4.2.0"));
        rig.Ledger.BootOnlyPartsOf(PooledPartsRig.FixtureTypeId)!.TryGetVersion(BootOnlyPartKinds.AlertSubscribers, out var version).Should().BeTrue();
        version.Should().Be("4.2.0");
    }

    [Fact]
    public async Task A_pooled_owner_with_subscribers_only_is_swapped_in_at_boot_and_late()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar([owner]);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        await registrar.RegisterAtBootAsync(CancellationToken.None);
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeTrue();
        rig.AlertSubscribers.Replacements.Should().BeEmpty("a describe failure registers nothing yet");

        rig.Types.Parts = (_, _, _) => Task.FromResult(Subscribers(One));
        rig.Replicas.Publish();
        await registrar.RegisterLateAsync(CancellationToken.None).WaitAsync(HangGuard);

        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        LastSwapped().Select(entry => entry.Name).Should().Equal(One);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).AlertSubscribers.Should().Be(AlertSubscriberSwapOutcome.Live(PooledPartsRig.Version));
    }

    [Fact]
    public async Task An_update_that_drops_a_subscriber_class_withdraws_its_slot()
    {
        var owner = rig.Owner();
        var registrar = rig.Registrar();
        rig.Types.Parts = (_, _, _) => Task.FromResult(Subscribers(One, Two));
        var first = await registrar.PrepareAsync(owner, "1.0.0", BootOnlyPartKinds.None, CancellationToken.None);
        await first.AlertSubscribers!.CompleteAsync([], null, RegistryCommits.Immediate, CancellationToken.None);

        rig.Types.Parts = (_, _, _) => Task.FromResult(Subscribers(Two));
        var second = await registrar.PrepareAsync(owner with { Version = "2.0.0" }, "2.0.0", BootOnlyPartKinds.None, CancellationToken.None);
        await second.AlertSubscribers!.CompleteAsync([], null, RegistryCommits.Immediate, CancellationToken.None);

        LastSwapped().Select(entry => entry.Name).Should().Equal(Two);

        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts());
        var third = await registrar.PrepareAsync(owner with { Version = "3.0.0" }, "3.0.0", BootOnlyPartKinds.None, CancellationToken.None);
        await third.AlertSubscribers!.CompleteAsync([], null, RegistryCommits.Immediate, CancellationToken.None);

        LastSwapped().Should().BeEmpty("the new version describes no subscriber while the old one holds slots");
        rig.Records.Read(PooledPartsRig.FixtureTypeId).AlertSubscribers.Should().Be(AlertSubscriberSwapOutcome.Live("3.0.0"));
    }

    [Fact]
    public async Task A_pooled_owner_without_described_subscribers_and_without_slots_gets_no_swap()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts());

        var prepared = await rig.Registrar().PrepareAsync(owner, "1.0.0", BootOnlyPartKinds.None, CancellationToken.None);

        prepared.AlertSubscribers.Should().BeNull();
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("factory_failed")]
    public async Task A_refused_owner_s_slots_are_withdrawn_and_never_retried(string refusal)
    {
        var owner = refusal == "selection"
            ? new PooledPartsOwner(PooledPartsRig.FixtureTypeId, PooledPartsRig.FixturePath, PooledPartsRig.Version, PluginManifestPermissions.Empty)
            : rig.Owner();
        rig.AlertSubscribers.Holding.Add(PooledPartsRig.FixtureTypeId);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(
            new PooledPluginCallException(PluginCallCodes.FactoryFailed, "The pool refuses the type."));
        var registrar = rig.Registrar([owner]);

        await registrar.RegisterAtBootAsync(CancellationToken.None);

        LastSwapped().Should().BeEmpty();
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeFalse();
        var outcome = rig.Records.Read(PooledPartsRig.FixtureTypeId).AlertSubscribers!;
        outcome.Result.Should().Be(PartSwapResult.NotSwapped);
        outcome.Version.Should().Be(owner.Version);
        outcome.Reason.Should().Be(rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Reason);
        rig.Log.At(LogLevel.Information).Should().NotContain(line => line.Contains("alert subscribers live"));
    }

    [Fact]
    public async Task A_describe_failure_keeps_the_slots_and_goes_late()
    {
        var owner = rig.Owner();
        rig.AlertSubscribers.Holding.Add(PooledPartsRig.FixtureTypeId);
        rig.Types.Parts = (_, _, _) => Task.FromException<PluginPartsDescriptor>(PooledCallFailures.PoolNotRunning());
        var registrar = rig.Registrar([owner]);

        await registrar.RegisterAtBootAsync(CancellationToken.None);

        rig.AlertSubscribers.Replacements.Should().BeEmpty();
        rig.AlertSubscribers.Holding.Should().Contain(PooledPartsRig.FixtureTypeId);
        registrar.IsLate(PooledPartsRig.FixtureTypeId).Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_block_shape_leaves_the_subscribers_registered()
    {
        var owner = rig.Owner();
        var unregistered = PooledPartsRig.FixtureBlock("pool-fixture.echo") with
        {
            BlockTypeId = "pool-fixture.unregistered",
            Inputs = [PooledPartsRig.FixtureBlock("pool-fixture.echo").Inputs[0] with { Type = "Gadget" }],
        };
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor([unregistered], [], [new AlertSubscriberDescriptor(One)]));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!.Result.Should().Be(PartSwapResult.NotSwapped);
        LastSwapped().Select(entry => entry.Name).Should().Equal(One);
    }

    [Fact]
    public async Task A_subscriber_name_that_is_null_or_over_the_bound_refuses_that_subscriber_alone()
    {
        var owner = rig.Owner();
        var longName = new string('x', PoolCallLimits.MaxErrorMessageLength + 1);
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor(
            [], [], [new AlertSubscriberDescriptor("Good"), new AlertSubscriberDescriptor(null!), new AlertSubscriberDescriptor(longName)]));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        LastSwapped().Select(entry => entry.Name).Should().Equal("Good");
        rig.Log.At(LogLevel.Error).Should().HaveCount(2).And.NotContain(line => line.Contains(longName));
    }

    [Fact]
    public async Task A_class_the_description_names_twice_is_registered_once()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(Subscribers(One, One, Two));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        LastSwapped().Select(entry => entry.Name).Should().Equal(One, Two);
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain(One);
    }
}
