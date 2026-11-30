using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class ButtonListFindingTests
{
    private static readonly DeviceReference Button = new("automation", Guid.NewGuid(), "trigger:t:buttonIndex:2", Guid.NewGuid(),
        null, null, 2, DeviceReferenceKind.ButtonEvent);

    private static readonly CapabilityAvailabilityDescriptor Listless = new(DeviceType.SceneController, []);

    private static readonly CapabilityAvailabilityDescriptor Listed = new(DeviceType.SceneController,
        [new CapabilityAvailability("scenecontroller.channels", CapabilityKind.Channel, false, "Buttons")
        {
            Channels = [new ChannelDeclaration(2, "b2", "Button 2", Controllable: false)],
        }]);

    private static IReadOnlyList<DeviceModelFindingProposal> Scan(CapabilityAvailabilityDescriptor descriptor,
        bool dropped = false, bool open = false)
    {
        IReadOnlySet<DeviceModelReferenceKey>? held = open
            ? new HashSet<DeviceModelReferenceKey> { new(Button.ObjectType, Button.ObjectId, Button.Reference) }
            : null;
        var input = new DeviceModelScanInput(ScanSources.From([descriptor]), new Dictionary<ChannelRenumberKey, int?>(), null, dropped, held);
        return DeviceModelRevalidator.EvaluateReferences(input, [Button], RevalidationMode.Structural, ScanScope.Complete).Findings;
    }

    [Fact]
    public void A_remote_that_never_listed_its_buttons_raises_nothing_on_any_scan()
    {
        Scan(Listless).Should().BeEmpty();
    }

    [Fact]
    public void A_dropped_list_raises_the_finding_on_that_scan_and_on_a_later_scan_without_the_event()
    {
        Scan(Listless, dropped: true).Should().ContainSingle().Which.Code.Should().Be("device.channel.missing");
        Scan(Listless, open: true).Should().ContainSingle().Which.Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void A_re_added_list_clears_the_held_finding()
    {
        Scan(Listed, open: true).Should().BeEmpty();
    }
}
