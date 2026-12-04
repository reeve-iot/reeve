using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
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

    private readonly PooledPartsRig rig = new(PooledPartsRig.FixtureTypeId);

    public static TheoryData<string, bool> OverlongPositions => new(Positions.Select(position => (position.Key, false)));

    public static TheoryData<string, bool> MissingPositions => new(Positions.Where(position => !position.Nullable).Select(position => (position.Key, true)));

    public void Dispose() => rig.Dispose();

    [Theory]
    [MemberData(nameof(OverlongPositions))]
    [MemberData(nameof(MissingPositions))]
    public async Task A_trigger_text_that_is_null_or_over_the_bound_refuses_that_trigger_type_alone(string position, bool missing)
    {
        var owner = rig.Owner();
        var bad = Positions.Single(candidate => candidate.Key == position).Set(Described(BadId), missing ? null : LongText);
        if (position == "TriggerTypeDescriptor.TriggerTypeId")
        {
            bad = bad with { TriggerTypeId = missing ? null! : BadId + LongText };
        }

        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor([], [Described(GoodId), bad], []));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.TriggerTypes.GetAll().Select(factory => factory.TriggerTypeId).Should().Equal(GoodId);
        rig.Log.At(LogLevel.Error).Should().ContainSingle().Which.Should().NotContain(LongText);
        rig.Reloader.DrainTypeRestarts().Should().Equal(GoodId);
    }

    [Fact]
    public async Task An_alert_subscriber_text_that_is_null_or_over_the_bound_refuses_that_subscriber_alone()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor(
            [], [], [new AlertSubscriberDescriptor("Good"), new AlertSubscriberDescriptor(null!), new AlertSubscriberDescriptor(LongText)]));

        var described = await rig.Registrar().DescribeAsync(owner, CancellationToken.None);

        described.AlertSubscribers.Should().Equal("Good");
        rig.Log.At(LogLevel.Error).Should().HaveCount(2).And.NotContain(line => line.Contains(LongText));
    }

    [Fact]
    public async Task A_null_element_in_a_described_list_refuses_that_part_alone()
    {
        var owner = rig.Owner();
        rig.Types.Parts = (_, _, _) => Task.FromResult(new PluginPartsDescriptor(
            [PooledPartsRig.FixtureBlock("pool-fixture.echo"), null!, PooledPartsRig.FixtureBlock("pool-fixture.echo") with { BlockTypeId = "pool-fixture.hollow", Inputs = [null!] }],
            [Described(GoodId), null!, Described(BadId) with { ConfigurationSchema = [null!] }],
            [new AlertSubscriberDescriptor("Good"), null!]));

        var described = await rig.Registrar().DescribeAsync(owner, CancellationToken.None);

        described.Refusal.Should().BeNull();
        described.BlockRefusal.Should().BeNull();
        described.Blocks.Select(block => block.BlockTypeId).Should().Equal("pool-fixture.echo");
        described.Triggers.Select(trigger => trigger.TriggerTypeId).Should().Equal(GoodId);
        described.AlertSubscribers.Should().Equal("Good");
        described.Refused.Should().BeEquivalentTo("(null entry)", "pool-fixture.hollow");
        rig.Log.At(LogLevel.Error).Should().HaveCount(5);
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
