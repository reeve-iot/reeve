using System.ComponentModel.DataAnnotations;
using System.Reflection;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Application.Tests.Contracts;

public sealed class DeviceEventConfidenceRangeTests
{
    private static readonly Type[] MirroredContracts = [typeof(DeviceEventPayload), typeof(DeviceEventLogResponse)];

    internal static IEnumerable<string> BoundedMemberNames(Type contract)
        => contract.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetCustomAttribute<RangeAttribute>() is not null)
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal);

    public static TheoryData<Type, string> BoundedMembers()
    {
        var data = new TheoryData<Type, string>();
        foreach (var contract in MirroredContracts)
        {
            foreach (var memberName in BoundedMemberNames(contract))
            {
                data.Add(contract, memberName);
            }
        }

        return data;
    }

    [Fact]
    public void The_camera_members_documented_as_a_fraction_still_declare_the_bound()
    {
        var expected = new[] { nameof(DeviceEventPayload.Confidence), nameof(DeviceEventPayload.PlateScore) };

        BoundedMemberNames(typeof(DeviceEventPayload)).Should().Contain(expected);
        BoundedMemberNames(typeof(DeviceEventLogResponse)).Should().Contain(expected);
    }

    [Theory]
    [MemberData(nameof(BoundedMembers))]
    public void A_bounded_member_declares_the_documented_zero_to_one_bound(Type contract, string memberName)
    {
        var member = contract.GetProperty(memberName, BindingFlags.Public | BindingFlags.Instance);
        member.Should().NotBeNull($"{contract.Name} is expected to carry a {memberName} member");

        var range = member!.GetCustomAttribute<RangeAttribute>();
        range.Should().NotBeNull(
            $"{contract.Name}.{memberName} documents a 0..1 range, so the bound must be declared, not merely described");
        range!.Minimum.Should().Be(0.0);
        range.Maximum.Should().Be(1.0);
    }

    [Theory]
    [MemberData(nameof(BoundedMembers))]
    public void The_declared_bound_actually_rejects_a_percentage(Type contract, string memberName)
    {
        var range = contract
            .GetProperty(memberName, BindingFlags.Public | BindingFlags.Instance)!
            .GetCustomAttribute<RangeAttribute>()!;

        range.IsValid(92.0).Should().BeFalse();
        range.IsValid(-0.5).Should().BeFalse();
        range.IsValid(0.92).Should().BeTrue();
        range.IsValid(0.0).Should().BeTrue();
        range.IsValid(1.0).Should().BeTrue();
        range.IsValid(null).Should().BeTrue("null means the camera reported no value, which is legal");
    }

    [Fact]
    public void The_history_response_mirrors_every_payload_member()
    {
        var payloadMembers = typeof(DeviceEventPayload)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .Where(n => n != "EqualityContract" && n != nameof(DeviceEventPayload.Steps))
            .ToArray();

        var responseMembers = typeof(DeviceEventLogResponse)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        payloadMembers.Should().NotBeEmpty().And.OnlyContain(
            name => responseMembers.Contains(name),
            "DeviceEventLogResponse is the flattened mirror of DeviceEventPayload — a payload member with "
            + "no counterpart is detail that reaches automations and vanishes from history");
    }
}
