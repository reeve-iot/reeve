using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPartTextBoundTests : IDisposable
{
    private const string GoodId = "pool-fixture.good";
    private const string BadId = "pool-fixture.bad";

    private static readonly string LongText = new('q', PoolCallLimits.MaxErrorMessageLength * 2);

    private static readonly IReadOnlyList<(string Key, bool Nullable, Func<TriggerTypeDescriptor, string?, TriggerTypeDescriptor> Set)> Positions =
    [
        ("TriggerTypeDescriptor.TriggerTypeId", false, (trigger, text) => trigger with { TriggerTypeId = text! }),
        ("TriggerTypeDescriptor.DisplayName", false, (trigger, text) => trigger with { DisplayName = text! }),
        ("TriggerTypeDescriptor.Description", false, (trigger, text) => trigger with { Description = text! }),
        ("PluginConfigField.Name", false, (trigger, text) => WithField(trigger, field => field with { Name = text! })),
        ("PluginConfigField.Label", false, (trigger, text) => WithField(trigger, field => field with { Label = text! })),
        ("PluginConfigField.DefaultValue", true, (trigger, text) => WithField(trigger, field => field with { DefaultValue = text })),
        ("PluginConfigField.Description", true, (trigger, text) => WithField(trigger, field => field with { Description = text })),
        ("PluginConfigFieldOption.Value", false, (trigger, text) => WithOption(trigger, option => option with { Value = text! })),
        ("PluginConfigFieldOption.Label", false, (trigger, text) => WithOption(trigger, option => option with { Label = text! })),
        ("TriggerPayloadFieldDescriptor.Name", false, (trigger, text) => WithPayload(trigger, field => field with { Name = text! })),
        ("TriggerPayloadFieldDescriptor.Type", false, (trigger, text) => WithPayload(trigger, field => field with { Type = text! })),
        ("TriggerPayloadFieldDescriptor.Description", false, (trigger, text) => WithPayload(trigger, field => field with { Description = text! })),
    ];

    private readonly PooledPartsRig rig = new();

    public static TheoryData<string, bool> OverlongPositions => new(Positions.Select(position => (position.Key, false)));

    public static TheoryData<string, bool> MissingPositions => new(Positions.Where(position => !position.Nullable).Select(position => (position.Key, true)));

    public void Dispose() => rig.Dispose();

    [Theory]
    [MemberData(nameof(OverlongPositions))]
    [MemberData(nameof(MissingPositions))]
    public async Task A_trigger_text_that_is_null_or_over_the_bound_refuses_that_trigger_type_alone(string position, bool missing)
    {
        var bad = Positions.Single(candidate => candidate.Key == position).Set(Described(BadId), missing ? null : LongText);
        if (position == "TriggerTypeDescriptor.TriggerTypeId")
        {
            bad = bad with { TriggerTypeId = missing ? null! : BadId + LongText };
        }

        var owner = rig.Owner(parts: new PluginPartsDescriptor([], [Described(GoodId), bad], []));

        await rig.Registrar([owner]).RegisterBootAsync(CancellationToken.None);

        rig.TriggerTypes.GetAll().Select(factory => factory.TriggerTypeId).Should().Equal(GoodId);
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().NotContain(LongText);
        rig.Reloader.DrainTypeRestarts(_ => true).Should().Equal(GoodId);
    }

    [Fact]
    public void An_alert_subscriber_text_that_is_null_or_over_the_bound_refuses_that_subscriber_alone()
    {
        var owner = rig.Owner(parts: new PluginPartsDescriptor(
            [], [], [new AlertSubscriberDescriptor("Good"), new AlertSubscriberDescriptor(null!), new AlertSubscriberDescriptor(LongText)]));

        var described = rig.Registrar().Describe(owner);

        described.AlertSubscribers.Should().Equal("Good");
        rig.Log.At(LogLevel.Error).Should().HaveCount(2).And.NotContain(line => line.Contains(LongText));
    }

    [Fact]
    public void A_null_element_in_a_declared_list_refuses_that_part_alone()
    {
        var owner = rig.Owner(parts: new PluginPartsDescriptor(
            [PooledPartsRig.FixtureBlock("pool-fixture.echo"), null!, PooledPartsRig.FixtureBlock("pool-fixture.echo") with { BlockTypeId = "pool-fixture.hollow", Inputs = [null!] }],
            [Described(GoodId), null!, Described(BadId) with { ConfigurationSchema = [null!] }],
            [new AlertSubscriberDescriptor("Good"), null!]));

        var described = rig.Registrar().Describe(owner);

        described.Refusal.Should().BeNull();
        described.Blocks.Select(block => block.BlockTypeId).Should().Equal("pool-fixture.echo");
        described.Triggers.Select(trigger => trigger.TriggerTypeId).Should().Equal(GoodId);
        described.AlertSubscribers.Should().Equal("Good");
        described.Refused.Should().BeEquivalentTo("(null entry)", "pool-fixture.hollow");
        rig.Log.At(LogLevel.Error).Should().HaveCount(5);
    }

    [Fact]
    public void A_refused_block_carries_a_fixed_reason_without_the_text_it_was_refused_for()
    {
        var shared = PooledPartsRig.FixtureBlock("pool-fixture.echo") with
        {
            BlockTypeId = "pool-fixture.shared",
            Inputs = [new BlockPortDescriptor("secret-port", "Port", "string", false, null, [], false)],
            Outputs = [new BlockPortDescriptor("secret-port", "Port", "string", false, null, [], false)],
        };
        var tooLong = PooledPartsRig.FixtureBlock("pool-fixture.echo") with { BlockTypeId = "pool-fixture.long", Description = LongText };
        var missing = PooledPartsRig.FixtureBlock("pool-fixture.echo") with { BlockTypeId = "pool-fixture.missing", DisplayName = null! };
        var owner = rig.Owner(parts: new PluginPartsDescriptor([shared, tooLong, missing], [], []));

        var described = rig.Registrar().Describe(owner);

        described.RefusedBlocks.Select(block => block.BlockTypeId).Should().Equal("pool-fixture.shared", "pool-fixture.long", "pool-fixture.missing");
        described.RefusedBlocks.Select(block => block.Reason).Should().OnlyHaveUniqueItems()
            .And.NotContain(reason => reason.Contains("secret-port") || reason.Contains(LongText));
    }

    [Fact]
    public void Every_text_member_of_the_trigger_description_has_a_position()
    {
        var covered = Positions.Select(position => position.Key).Append("AlertSubscriberDescriptor.TypeName").ToHashSet();

        var members = new[]
        {
            typeof(TriggerTypeDescriptor), typeof(PluginConfigField), typeof(PluginConfigFieldOption),
            typeof(TriggerPayloadFieldDescriptor), typeof(AlertSubscriberDescriptor),
        }.SelectMany(TextMembers).ToHashSet();

        members.Except(covered).Should().BeEmpty("a text member of the description needs a position that the bound is proven for");
        covered.Except(members).Should().BeEmpty();
    }

    private static IEnumerable<string> TextMembers(Type record) =>
        record.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.PropertyType == typeof(string))
            .Select(property => $"{record.Name}.{property.Name}");

    private static TriggerTypeDescriptor Described(string triggerTypeId) =>
        PooledTriggerFactoryTests.Descriptor(triggerTypeId);

    private static TriggerTypeDescriptor WithField(TriggerTypeDescriptor trigger, Func<PluginConfigField, PluginConfigField> change) =>
        trigger with { ConfigurationSchema = [change(trigger.ConfigurationSchema[0]), .. trigger.ConfigurationSchema.Skip(1)] };

    private static TriggerTypeDescriptor WithOption(TriggerTypeDescriptor trigger, Func<PluginConfigFieldOption, PluginConfigFieldOption> change)
    {
        var select = trigger.ConfigurationSchema[2];
        var options = select.Options!;
        return trigger with
        {
            ConfigurationSchema = [trigger.ConfigurationSchema[0], trigger.ConfigurationSchema[1], select with { Options = [change(options[0]), options[1]] }],
        };
    }

    private static TriggerTypeDescriptor WithPayload(TriggerTypeDescriptor trigger, Func<TriggerPayloadFieldDescriptor, TriggerPayloadFieldDescriptor> change) =>
        trigger with { FirePayloadSchema = [change(trigger.FirePayloadSchema[0]), .. trigger.FirePayloadSchema.Skip(1)] };
}
