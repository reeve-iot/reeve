using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class DeviceRehomePlannerTests
{
    [Theory]
    [MemberData(nameof(TransitionMatrix))]
    public void Plans_type_transitions(DeviceType logical, DeviceType reported, int sources, bool candidate,
        DeviceRehomeAction action, bool retireOwner)
    {
        DeviceRehomePlanner.Plan(logical, reported, sources, candidate).Should().Be(new DeviceRehomePlan(action, retireOwner));
    }

    public static IEnumerable<object[]> TransitionMatrix
    {
        get
        {
            foreach (var (logical, reported, same, assign) in new[]
            {
                (DeviceType.Light, DeviceType.Unknown, true, false),
                (DeviceType.Unknown, DeviceType.Unknown, true, false),
                (DeviceType.Unknown, DeviceType.Light, false, true),
                (DeviceType.Light, DeviceType.Light, true, false),
                (DeviceType.Light, DeviceType.Switch, false, false),
                (DeviceType.Switch, DeviceType.Light, false, false),
            })
            foreach (var count in new[] { 1, 2 })
            foreach (var candidate in new[] { false, true })
            {
                var action = same ? DeviceRehomeAction.None : assign ? DeviceRehomeAction.AssignInPlace
                    : candidate ? DeviceRehomeAction.ReturnTo : DeviceRehomeAction.RehomeToNew;
                var retireOwner = !same && !assign && count == 1;
                yield return [logical, reported, count, candidate, action, retireOwner];
            }
        }
    }
}
