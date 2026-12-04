using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledBlockTextBoundTests : IDisposable
{
    private const string EchoId = "pool-fixture.echo";
    private const string WideId = "wide";

    private static readonly string LongText = new('q', PoolCallLimits.MaxErrorMessageLength * 2);

    private static readonly IReadOnlyList<(string Key, Func<BlockTypeDescriptor, BlockTypeDescriptor> Overlong)> Positions = BuildPositions();

    private readonly PooledPartsRig rig = new(PooledPartsRig.FixtureTypeId);

    public static TheoryData<string> PositionNames => new(Positions.Select(position => position.Key));

    public void Dispose() => rig.Dispose();

    [Theory]
    [MemberData(nameof(PositionNames))]
    public async Task A_block_with_an_over_long_text_at_any_position_is_refused_alone_and_no_uncut_text_is_logged_or_stored(string position)
    {
        var owner = rig.Owner();
        var wide = Positions.Single(candidate => candidate.Key == position).Overlong(WideBlock());
        rig.Types.Parts = (_, _, _) => Task.FromResult(PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId), wide));

        await rig.Registrar([owner]).RegisterAtBootAsync(CancellationToken.None);

        rig.Blocks.Find(EchoId).Should().NotBeNull();
        rig.Blocks.Find(wide.BlockTypeId).Should().BeNull();
        rig.BlockLogCapture.At(LogLevel.Error).Should().NotContain(line => line.Contains(LongText));
        rig.Log.At(LogLevel.Error).Should().NotContain(line => line.Contains(LongText));
        var outcome = rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks!;
        outcome.Refused.Should().ContainSingle().Which.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength);
        outcome.Reason.Should().BeNull();
    }

    [Fact]
    public void Every_text_member_of_the_description_records_has_a_position()
    {
        var covered = Positions.Select(position => position.Key.Split('@')[0]).ToHashSet();

        var members = TextMembers(typeof(BlockTypeDescriptor), []).ToHashSet();

        members.Except(covered).Should().BeEmpty("a text member of the description needs a position that the bound is proven for");
        covered.Except(members).Should().BeEmpty();
    }

    private static IEnumerable<string> TextMembers(Type record, HashSet<Type> visited)
    {
        if (!visited.Add(record))
        {
            yield break;
        }

        foreach (var property in record.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var type = property.PropertyType;
            var element = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ? type.GetGenericArguments()[0] : type;
            if (element == typeof(string))
            {
                yield return $"{record.Name}.{property.Name}";
            }
            else if (element.IsClass && element.Namespace == record.Namespace)
            {
                foreach (var nested in TextMembers(element, visited))
                {
                    yield return nested;
                }
            }
        }
    }

    private static BlockTypeDescriptor WideBlock()
    {
        var echo = PooledPartsRig.FixtureBlock(EchoId);
        BlockPortDescriptor Port(string name) => echo.Inputs[0] with
        {
            Name = name,
            DisplayName = name,
            AllowedValues = ["allowed"],
            ScopeVariables = [new BlockScopeVariableDescriptor(name + "Var", "string")],
        };

        return echo with
        {
            BlockTypeId = WideId,
            Source = "source",
            RunsWorkflowFrom = null,
            Inputs = [Port("In")],
            Outputs = [Port("Out")],
            ConfigurationSchema = [new BlockConfigFieldDescriptor("Field", "Label", BlockConfigFieldType.Enum, false, "default", "description", ["allowed"])],
            TypeParameters = [new BlockTypeParameterDescriptor("T", ["constraint"])],
            SubCanvases = [new BlockSubCanvasDescriptor("Body", [Port("BodyIn")], [Port("BodyOut")])],
        };
    }

    private static IReadOnlyList<(string, Func<BlockTypeDescriptor, BlockTypeDescriptor>)> BuildPositions()
    {
        var positions = new List<(string, Func<BlockTypeDescriptor, BlockTypeDescriptor>)>
        {
            ("BlockTypeDescriptor.BlockTypeId", block => block with { BlockTypeId = WideId + LongText }),
            ("BlockTypeDescriptor.DisplayName", block => block with { DisplayName = LongText }),
            ("BlockTypeDescriptor.Description", block => block with { Description = LongText }),
            ("BlockTypeDescriptor.Category", block => block with { Category = LongText }),
            ("BlockTypeDescriptor.Source", block => block with { Source = LongText }),
            ("BlockTypeDescriptor.RunsWorkflowFrom", block => block with { RunsWorkflowFrom = LongText }),
            ("BlockConfigFieldDescriptor.Name", block => WithField(block, field => field with { Name = LongText })),
            ("BlockConfigFieldDescriptor.Label", block => WithField(block, field => field with { Label = LongText })),
            ("BlockConfigFieldDescriptor.DefaultValue", block => WithField(block, field => field with { DefaultValue = LongText })),
            ("BlockConfigFieldDescriptor.Description", block => WithField(block, field => field with { Description = LongText })),
            ("BlockConfigFieldDescriptor.AllowedValues", block => WithField(block, field => field with { AllowedValues = ["allowed", LongText] })),
            ("BlockTypeParameterDescriptor.Name", block => block with { TypeParameters = [new BlockTypeParameterDescriptor(LongText, ["constraint"])] }),
            ("BlockTypeParameterDescriptor.Constraints", block => block with { TypeParameters = [new BlockTypeParameterDescriptor("T", ["constraint", LongText])] }),
            ("BlockSubCanvasDescriptor.Name", block => block with { SubCanvases = [block.SubCanvases[0] with { Name = LongText }] }),
        };

        var portPlaces = new (string Place, Func<BlockTypeDescriptor, Func<BlockPortDescriptor, BlockPortDescriptor>, BlockTypeDescriptor> Apply)[]
        {
            ("Inputs", (block, change) => block with { Inputs = [change(block.Inputs[0])] }),
            ("Outputs", (block, change) => block with { Outputs = [change(block.Outputs[0])] }),
            ("SubCanvasInputs", (block, change) => block with { SubCanvases = [block.SubCanvases[0] with { Inputs = [change(block.SubCanvases[0].Inputs[0])] }] }),
            ("SubCanvasOutputs", (block, change) => block with { SubCanvases = [block.SubCanvases[0] with { Outputs = [change(block.SubCanvases[0].Outputs[0])] }] }),
        };
        var portMembers = new (string Member, Func<BlockPortDescriptor, BlockPortDescriptor> Change)[]
        {
            ("BlockPortDescriptor.Name", port => port with { Name = LongText }),
            ("BlockPortDescriptor.DisplayName", port => port with { DisplayName = LongText }),
            ("BlockPortDescriptor.Type", port => port with { Type = LongText }),
            ("BlockPortDescriptor.AllowedValues", port => port with { AllowedValues = ["allowed", LongText] }),
            ("BlockScopeVariableDescriptor.Name", port => port with { ScopeVariables = [new BlockScopeVariableDescriptor(LongText, "string")] }),
            ("BlockScopeVariableDescriptor.Type", port => port with { ScopeVariables = [new BlockScopeVariableDescriptor("Var", LongText)] }),
        };
        foreach (var (place, apply) in portPlaces)
        {
            foreach (var (member, change) in portMembers)
            {
                positions.Add(($"{member}@{place}", block => apply(block, change)));
            }
        }

        return positions;
    }

    private static BlockTypeDescriptor WithField(BlockTypeDescriptor block, Func<BlockConfigFieldDescriptor, BlockConfigFieldDescriptor> change) =>
        block with { ConfigurationSchema = [change(block.ConfigurationSchema[0])] };
}
