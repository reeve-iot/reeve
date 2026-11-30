using System.Reflection;
using AwesomeAssertions;
using Reeve.MatterBridge.Protocol;
using Xunit;

namespace Reeve.MatterBridge.Protocol.Tests;

public sealed class MatterBridgeKindSetCompletenessTests
{
    private static IEnumerable<string> DeclaredConstants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    [Fact]
    public void Every_declared_DATA_kind_is_in_the_All_set()
    {
        var declared = DeclaredConstants(typeof(MatterBridgeDataKinds)).ToArray();

        declared.Should().NotBeEmpty("the reflection must actually find the constants, or this guard is vacuous");
        MatterBridgeDataKinds.All.Should().BeEquivalentTo(
            declared,
            "a DATA kind missing from All is a wire tag nothing recognises at runtime");
    }

    [Fact]
    public void Every_declared_COMMAND_kind_is_in_the_All_set()
    {
        var declared = DeclaredConstants(typeof(MatterBridgeCommandKinds)).ToArray();

        declared.Should().NotBeEmpty("the reflection must actually find the constants, or this guard is vacuous");
        MatterBridgeCommandKinds.All.Should().BeEquivalentTo(
            declared,
            "a COMMAND kind missing from All is a wire tag nothing recognises at runtime");
    }

    [Fact]
    public void The_two_kind_spaces_do_not_overlap()
    {
        MatterBridgeDataKinds.All.Should().NotIntersectWith(MatterBridgeCommandKinds.All);
    }
}
