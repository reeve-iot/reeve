using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class CameraCapabilityGroupTests
{
    private static ToggleControlRow Toggle(string key, string label, bool? isOn = false, bool controllable = true)
        => new(key, label, controllable, isOn, _ => Task.CompletedTask);

    private static NumberControlRow Number(string key, string label, double value, double? min = 0, double? max = 100)
        => new(key, label, true, min, max, 1, "percent", value, _ => Task.CompletedTask);

    private static ReadingControlRow Reading(string key, string label, string display)
        => new(key, label, CapabilityKind.Enum, display);

    private static EnumControlRow EnumRow(string key, string label)
        => new(key, label, true, ["idle", "streaming"], "idle", isOpenEnum: false, _ => Task.CompletedTask);

    [Fact]
    public void BandsFollowTheDeclaredOrderAndOnlyAppearWhenTheyHaveRows()
    {
        var result = CameraCapabilityGroups.Build([
            Toggle("camera.chimeEnabled", "Chime"),
            Number("camera.zoom", "Zoom", 40),
            Toggle("camera.livestreamPrivacy", "Livestream privacy"),
        ]);

        result.Groups.Select(group => group.Title).Should().Equal("Pan, tilt & zoom", "Privacy", "Chime");
    }

    [Fact]
    public void TheFirstActionableBandOpensAndTheRestStayShut()
    {
        var result = CameraCapabilityGroups.Build([
            Number("camera.zoom", "Zoom", 40),
            Toggle("camera.livestreamPrivacy", "Livestream privacy"),
            Toggle("camera.chimeEnabled", "Chime"),
        ]);

        result.Groups.Select(group => group.IsExpanded).Should().Equal(true, false, false);
    }

    [Fact]
    public void ABandOfReadingsAloneDoesNotConsumeTheOpenSlot()
    {
        var result = CameraCapabilityGroups.Build([
            Toggle("camera.ptzMoving", "Ptz moving", isOn: false, controllable: false),
            Toggle("camera.livestreamPrivacy", "Livestream privacy"),
        ]);

        result.Groups.Single(group => group.Title == "Pan, tilt & zoom").IsExpanded.Should().BeFalse();
        result.Groups.Single(group => group.Title == "Privacy").IsExpanded.Should().BeTrue();
    }

    [Fact]
    public void TheTrailingBandCanWinTheOpenSlotWhenItIsTheOnlyActionableOne()
    {
        var result = CameraCapabilityGroups.Build([
            Toggle("camera.ptzMoving", "Ptz moving", isOn: false, controllable: false),
            Toggle("camera.somethingAddedLater", "Something added later"),
        ]);

        result.Groups.Single(group => group.Title == "Other").IsExpanded.Should().BeTrue();
    }

    [Fact]
    public void ASheetWithNothingActionableStillOpensItsFirstBand()
    {
        var result = CameraCapabilityGroups.Build([
            Toggle("camera.ptzMoving", "Ptz moving", isOn: false, controllable: false),
            Toggle("camera.livestreamPrivacy", "Livestream privacy", controllable: false),
        ]);

        result.Groups.Select(group => group.IsExpanded).Should().Equal(true, false);
    }

    [Fact]
    public void AHeaderNEVERTurnsSilenceIntoAClaimAboutTheDevice()
    {
        var group = CameraCapabilityGroups.Build([Toggle("camera.privacyShutter", "Shutter", isOn: null)]).Groups.Single();

        group.Summary.Should().Be("Shutter —");
    }

    [Fact]
    public void ASensorReadsAsWhatItSensedNotAsOnOrOff()
    {
        var group = CameraCapabilityGroups.Build([Toggle("camera.motion", "Motion", isOn: false, controllable: false)]).Groups.Single();

        group.Summary.Should().Be("Motion Clear");
    }

    [Fact]
    public void AControllableStreamStateKeepsItsControlInsteadOfBeingHoistedAway()
    {
        var controllable = EnumRow(CameraCapabilityGroups.StreamStateKey, "Stream state");

        var result = CameraCapabilityGroups.Build([controllable]);

        result.StreamState.Should().BeNull();
        result.Groups.SelectMany(group => group.Rows).Should().Contain(controllable);
    }

    [Fact]
    public void ACapabilityNoBandClaimsStillReachesTheSheet()
    {
        var result = CameraCapabilityGroups.Build([Toggle("camera.somethingAddedLater", "Something added later")]);

        var other = result.Groups.Single();
        other.Title.Should().Be("Other");
        other.Rows.Single().Key.Should().Be("camera.somethingAddedLater");
    }

    [Fact]
    public void StreamStateIsLiftedOutOfTheBandsEntirely()
    {
        var result = CameraCapabilityGroups.Build([
            Reading(CameraCapabilityGroups.StreamStateKey, "Stream state", "Streaming"),
            Toggle("camera.livestreamPrivacy", "Livestream privacy"),
        ]);

        result.StreamState!.Key.Should().Be(CameraCapabilityGroups.StreamStateKey);
        result.Groups.SelectMany(group => group.Rows).Should().NotContain(row => row.Key == CameraCapabilityGroups.StreamStateKey);
    }

    [Fact]
    public void ACollapsedBandStillReportsItsStateAndFollowsALivePush()
    {
        var shutter = Toggle("camera.privacyShutter", "Shutter", isOn: false);
        var group = CameraCapabilityGroups.Build([shutter]).Groups.Single();

        group.Summary.Should().Be("Shutter Open");

        shutter.SetStateSilently(true);

        group.Summary.Should().Be("Shutter Closed");
    }

    [Fact]
    public void ADetachedBandStopsFollowingTheRowsItWasBuiltOver()
    {
        var shutter = Toggle("camera.privacyShutter", "Shutter", isOn: false);
        var group = CameraCapabilityGroups.Build([shutter]).Groups.Single();

        group.Detach();
        shutter.SetStateSilently(true);

        group.Summary.Should().Be("Shutter Open");
    }

    [Fact]
    public void TogglingABandFlipsIt()
    {
        var group = CameraCapabilityGroups.Build([Toggle("camera.chimeEnabled", "Chime")]).Groups.Single();
        var opened = group.IsExpanded;

        group.ToggleCommand.Execute(null);

        group.IsExpanded.Should().Be(!opened);
    }

    [Fact]
    public void ABandHeaderFollowsAGANGInsideAChannelRow()
    {
        var left = Toggle("outlet.channels[0].isOn", "Left", isOn: false);
        var channel = new ChannelControlRow("outlet.channels", "Sockets", true, [left]);
        var group = CameraCapabilityGroups.Build([channel]).Groups.Single();

        group.Summary.Should().Be("Sockets 0/1 on");

        left.SetStateSilently(true);

        group.Summary.Should().Be("Sockets 1/1 on");
    }

    [Fact]
    public void TheOverflowCountLeadsTheSummarySoTailTruncationCannotEatIt()
    {
        var group = CameraCapabilityGroups.Build([
            Toggle("camera.microphoneMuted", "Mic muted"),
            Toggle("camera.speakerMuted", "Speaker muted"),
            Toggle("camera.microphoneAgc", "AGC"),
            EnumRow("camera.twoWayTalk", "Talk"),
        ]).Groups.Single();

        group.Summary.Should().StartWith("+1 more");
    }

    [Fact]
    public void SensorWordingDoesNotDependOnHowTheKeyIsCased()
    {
        var group = CameraCapabilityGroups.Build([
            Toggle("Camera.Motion", "Motion", isOn: true, controllable: false),
        ]).Groups.Single();

        group.Summary.Should().Be("Motion Detected");
    }

    [Fact]
    public void ABandKeepsAStableIdentityWhenItsHeaderIsReworded()
    {
        var group = CameraCapabilityGroups.Build([Toggle("camera.livestreamPrivacy", "Livestream privacy")]).Groups.Single();

        group.Slug.Should().Be("privacy");
        group.Slug.Should().NotBe(group.Title);
    }

    [Fact]
    public void AControllableStreamStateLeadsTheBandsRatherThanTrailingThemInOther()
    {
        var result = CameraCapabilityGroups.Build([
            Toggle("camera.livestreamPrivacy", "Livestream privacy"),
            EnumRow(CameraCapabilityGroups.StreamStateKey, "Stream state"),
        ]);

        result.Groups.First().Title.Should().Be("Stream");
        result.Groups.Should().NotContain(group => group.Title == "Other");
    }
}
