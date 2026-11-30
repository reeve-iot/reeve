using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using System.Collections.Specialized;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class CameraSheetControlsTests
{
    private static DeviceDetailViewModel BuildSut(TypedDeviceDetailResponse detail)
    {
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(detail),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };

        return new DeviceDetailViewModel(
            apiClient,
            new FakeOfflineCacheStore(),
            new FakeNavigator(),
            new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
    }

    private static TypedDeviceDetailResponse Camera(
        IReadOnlyList<CapabilityAvailability> capabilities,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        DeviceType deviceType = DeviceType.Camera)
    {
        var id = Guid.NewGuid();
        return new TypedDeviceDetailResponse(
            id, $"source-{id:N}", "Hallway camera", deviceType.ToString(), "Online",
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "Hallway",
            Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"), "cameras", "Cameras",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh",
            JsonSerializer.Deserialize<JsonElement>("{}"), true, [],
            new EffectiveDeviceAccessResponse(id, true, true, "role", null),
            [], [],
            new CapabilityAvailabilityDescriptor(deviceType, capabilities),
            state);
    }

    private static CapabilityAvailability Number(string key, string label, double min, double max, bool controllable = true)
        => new(key, CapabilityKind.Number, Controllable: controllable, label, Min: min, Max: max, Unit: "degree");

    private static CapabilityAvailability Toggle(string key, string label, bool controllable = true)
        => new(key, CapabilityKind.Toggle, controllable, label);

    private static readonly Dictionary<string, CanonicalCapabilityStateValue?> PtzState = new(StringComparer.OrdinalIgnoreCase)
    {
        ["camera.pan"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: -12),
        ["camera.livestreamPrivacy"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
        ["camera.motion"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
    };

    private static readonly CapabilityAvailability[] PtzCapabilities =
    [
        Number("camera.pan", "Pan", -170, 170),
        Toggle("camera.livestreamPrivacy", "Livestream privacy"),
        Toggle("camera.motion", "Motion", controllable: false),
    ];

    [Fact]
    public async Task ACameraSheetCarriesABandForEveryCapabilityTheDescriptorDeclares()
    {
        var sut = BuildSut(Camera(PtzCapabilities, PtzState));

        await sut.LoadAsync(Guid.NewGuid());

        sut.SheetKind.Should().Be(DeviceSheetKind.Camera);
        sut.CameraGroups.Select(group => group.Title).Should().Equal("Pan, tilt & zoom", "Privacy", "Detection");

        sut.CameraGroups.SelectMany(group => group.Rows).Select(row => row.Key)
            .Should().BeEquivalentTo([CameraPtzPadRow.PadKey, "camera.livestreamPrivacy", "camera.motion"]);
        sut.CameraGroups.SelectMany(group => group.Rows).OfType<CameraPtzPadRow>()
            .Should().ContainSingle().Which.Pan!.Key.Should().Be("camera.pan");
    }

    [Fact]
    public async Task AnAxisTheDescriptorDoesNotCallControllableKeepsItsOwnRowInsteadOfReachingThePad()
    {
        var sut = await LoadedAsync(Camera(
            [new CapabilityAvailability("camera.pan", CapabilityKind.Number, Controllable: false, "Pan", Min: -170, Max: 170, Unit: "degree")],
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["camera.pan"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: -12),
            }), advanced: true);

        sut.CameraGroups.SelectMany(group => group.Rows).Select(row => row.Key).Should().Equal("camera.pan");
        sut.CameraGroups.SelectMany(group => group.Rows).OfType<CameraPtzPadRow>().Should().BeEmpty();
    }

    [Fact]
    public async Task PanAndTiltDoNotReappearUnderOtherOnceThePadHasTakenThem()
    {
        var sut = BuildSut(Camera(
            [Number("camera.pan", "Pan", -170, 170), Number("camera.tilt", "Tilt", -15, 24)],
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["camera.pan"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: -12),
                ["camera.tilt"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 3),
            }));

        await sut.LoadAsync(Guid.NewGuid());

        sut.CameraGroups.Select(group => group.Title).Should().Equal("Pan, tilt & zoom");
        sut.CameraGroups.Single().Rows.Select(row => row.Key).Should().Equal(CameraPtzPadRow.PadKey);
    }

    [Fact]
    public async Task ACollapsedPtzBandStillReportsWhereTheCameraIsAimed()
    {
        var sut = BuildSut(Camera(
            [Number("camera.pan", "Pan", -170, 170), Number("camera.tilt", "Tilt", -15, 24)],
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["camera.pan"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: -12),
                ["camera.tilt"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 3),
            }));

        await sut.LoadAsync(Guid.NewGuid());

        var band = sut.CameraGroups.Single();
        band.Summary.Should().Contain("Pan").And.Contain("Tilt");
    }

    [Fact]
    public async Task ACameraThatDeclaresNothingKeepsItsPictureAndGrowsNoBands()
    {
        var sut = BuildSut(Camera([], new Dictionary<string, CanonicalCapabilityStateValue?>()));

        await sut.LoadAsync(Guid.NewGuid());

        sut.SheetKind.Should().Be(DeviceSheetKind.Camera);
        sut.CameraGroups.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceThatIsNotACameraBuildsNoBands()
    {
        var sut = BuildSut(Camera([Toggle("light.isOn", "On")],
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
            },
            DeviceType.Light));

        await sut.LoadAsync(Guid.NewGuid());

        sut.SheetKind.Should().NotBe(DeviceSheetKind.Camera);
        sut.CameraGroups.Should().BeEmpty();
        sut.HasCameraStreamState.Should().BeFalse();
    }

    [Fact]
    public async Task AReloadOfTheSAMEDeviceKeepsTheBandsTheOperatorOpened()
    {
        var deviceId = Guid.NewGuid();
        var sut = BuildSut(Camera(PtzCapabilities, PtzState));
        await sut.LoadAsync(deviceId);

        var privacy = sut.CameraGroups.Single(group => group.Title == "Privacy");
        privacy.ToggleCommand.Execute(null);
        privacy.IsExpanded.Should().BeTrue();

        await sut.LoadAsync(deviceId);

        sut.CameraGroups.Single(group => group.Title == "Privacy").IsExpanded.Should().BeTrue();
    }

    [Fact]
    public async Task OpeningA_DIFFERENT_CameraDoesNotInheritThePreviousOnesFolds()
    {
        var sut = BuildSut(Camera(PtzCapabilities, PtzState));
        await sut.LoadAsync(Guid.NewGuid());

        sut.CameraGroups.Single(group => group.Title == "Pan, tilt & zoom").ToggleCommand.Execute(null);
        await sut.LoadAsync(Guid.NewGuid());

        sut.CameraGroups.Single(group => group.Title == "Pan, tilt & zoom").IsExpanded.Should().BeTrue();
    }

    [Fact]
    public async Task TheStreamStateIsReportedOutsideTheBands()
    {
        var capabilities = PtzCapabilities.Append(
            new CapabilityAvailability("camera.streamState", CapabilityKind.Enum, Controllable: false, "Stream state",
                AllowedTokens: ["idle", "streaming"])).ToArray();
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(PtzState, StringComparer.OrdinalIgnoreCase)
        {
            ["camera.streamState"] = new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: "streaming"),
        };

        var sut = BuildSut(Camera(capabilities, state));
        await sut.LoadAsync(Guid.NewGuid());

        sut.HasCameraStreamState.Should().BeTrue();
        sut.CameraGroups.SelectMany(group => group.Rows).Should().NotContain(row => row.Key == "camera.streamState");
    }
    [Fact]
    public async Task ALiveValueFrameKeepsTheVeryBandObjectsTheSheetIsAlreadyRendering()
    {
        var detail = Camera(PtzCapabilities, PtzState);
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(detail),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(detail.Id);

        var before = sut.CameraGroups.ToArray();
        var resets = 0;
        sut.CameraGroups.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                resets++;
            }
        };

        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            detail.Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh"));

        resets.Should().Be(0);
        sut.CameraGroups.Should().Equal(before);
    }

    [Fact]
    public async Task ARetypedDeviceStillGetsItsBandsWithoutWaitingForAReload()
    {
        var camera = Camera(PtzCapabilities, PtzState, DeviceType.Camera);
        var asLight = camera with
        {
            DeviceType = DeviceType.Light.ToString(),
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, PtzCapabilities),
        };
        var current = asLight;
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(current),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(asLight.Id);
        sut.CameraGroups.Should().BeEmpty();

        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            asLight.Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh",
            AvailabilityDescriptor: camera.AvailabilityDescriptor));

        sut.CameraGroups.Should().NotBeEmpty();
    }

    [Fact]
    public async Task AViewerAccountStillGetsTheStreamStateAsAnOPERABLELookingRowRatherThanABlankLabel()
    {
        var detail = Camera(
            [new CapabilityAvailability("camera.streamState", CapabilityKind.Enum, Controllable: true, "Stream state",
                AllowedTokens: ["idle", "streaming"])],
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["camera.streamState"] = new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: "streaming"),
            }) with
        { EffectiveAccess = new EffectiveDeviceAccessResponse(Guid.NewGuid(), true, false, "viewer", null) };

        var sut = BuildSut(detail);
        await sut.LoadAsync(detail.Id);

        sut.HasCameraStreamState.Should().BeFalse();
        sut.CameraGroups.SelectMany(group => group.Rows).Should().Contain(row => row.Key == "camera.streamState");
    }

    private static readonly CapabilityAvailability[] AimCapabilities =
    [
        Number("camera.pan", "Pan", -170, 170),
        Number("camera.tilt", "Tilt", -15, 24),
        Toggle("camera.ptzMoving", "Ptz moving", controllable: false),
        Number("camera.zoom", "Zoom", 0, 10),
    ];

    private static readonly Dictionary<string, CanonicalCapabilityStateValue?> AimState = new(StringComparer.OrdinalIgnoreCase)
    {
        ["camera.pan"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: -12),
        ["camera.tilt"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 3),
        ["camera.ptzMoving"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
        ["camera.zoom"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 2),
    };

    private static async Task<DeviceDetailViewModel> LoadedAsync(
        TypedDeviceDetailResponse detail, bool advanced, ISessionManager? session = null, ICameraStills? stills = null)
    {
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(detail),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse(
                [], new Dictionary<string, object?> { ["viewMode"] = advanced ? "advanced" : "basic" })),
        };
        var sut = new DeviceDetailViewModel(
            apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient),
            sessionManager: session, cameraStills: stills);
        await sut.LoadAsync(detail.Id);
        return sut;
    }

    [Fact]
    public async Task BasicShowsThePadWithoutSlidersAndNoPtzMovingRow()
    {
        var sut = await LoadedAsync(Camera(AimCapabilities, AimState), advanced: false);

        var rows = sut.CameraGroups.SelectMany(group => group.Rows).ToList();
        var pad = rows.OfType<CameraPtzPadRow>().Should().ContainSingle().Subject;
        pad.ShowSliders.Should().BeFalse();
        rows.Select(row => row.Key).Should().NotContain("camera.ptzMoving");
        rows.Select(row => row.Key).Should().Contain("camera.zoom", "only the diagnostics go in Basic");
    }

    [Fact]
    public async Task AdvancedKeepsTheSlidersAndThePtzMovingRow()
    {
        var sut = await LoadedAsync(Camera(AimCapabilities, AimState), advanced: true);

        var rows = sut.CameraGroups.SelectMany(group => group.Rows).ToList();
        rows.OfType<CameraPtzPadRow>().Should().ContainSingle().Which.ShowSliders.Should().BeTrue();
        rows.Select(row => row.Key).Should().Contain("camera.ptzMoving");
    }

    [Fact]
    public async Task ACameraThatCannotMoveHasNoPadAndNoPtzBandInEitherMode()
    {
        var capabilities = new[] { Toggle("camera.livestreamPrivacy", "Livestream privacy") };
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["camera.livestreamPrivacy"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
        };

        foreach (var advanced in new[] { false, true })
        {
            var sut = await LoadedAsync(Camera(capabilities, state), advanced);

            sut.CameraGroups.SelectMany(group => group.Rows).OfType<CameraPtzPadRow>().Should().BeEmpty();
            sut.CameraGroups.Select(group => group.Slug).Should().Equal("privacy");
        }
    }

    [Fact]
    public async Task ACameraWithOnlyAMovingReportHasNoPtzBandInBasic()
    {
        var capabilities = new[] { Toggle("camera.ptzMoving", "Ptz moving", controllable: false) };
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["camera.ptzMoving"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
        };

        var basic = await LoadedAsync(Camera(capabilities, state), advanced: false);
        var advanced = await LoadedAsync(Camera(capabilities, state), advanced: true);

        basic.CameraGroups.Should().BeEmpty("a band with nothing left in it is not drawn, and the report is not 'Other' either");
        advanced.CameraGroups.Select(group => group.Slug).Should().Equal("ptz");
    }

    private sealed class SomeStill : ICameraStills
    {
        public void Clear()
        {
        }

        public Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken)
            => Task.FromResult<CameraStill?>(new CameraStill([1], DateTimeOffset.UtcNow));

        public void Forget(Guid cameraDeviceId)
        {
        }
    }

    private static TypedDeviceDetailResponse WithPrivacy(params (string Key, bool On)[] toggles)
    {
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(AimState, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, on) in toggles)
        {
            state[key] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: on);
        }

        var capabilities = AimCapabilities.Concat(toggles.Select(t => Toggle(t.Key, t.Key))).ToArray();
        return Camera(capabilities, state);
    }

    [Fact]
    public async Task LivestreamPrivacyOnHidesTheSheetPictureAndLoadsNoPage()
    {
        var sut = await LoadedAsync(WithPrivacy(("camera.livestreamPrivacy", true)), advanced: false, new FakeSessionManager(), new SomeStill());
        await sut.Picture.StillLoaded;

        sut.Picture.State.Should().Be(CameraPictureState.Hidden);
        sut.Picture.HasStill.Should().BeFalse();
        sut.CameraEmbedUrl.Should().BeNull("the web does not mount the stream under livestream privacy");
        sut.CanFullScreenCamera.Should().BeFalse();
    }

    [Fact]
    public async Task AClosedShutterShowsNoStillButStillLoadsThePage()
    {
        var sut = await LoadedAsync(WithPrivacy(("camera.privacyShutter", true)), advanced: false, new FakeSessionManager(), new SomeStill());
        await sut.Picture.StillLoaded;

        sut.Picture.State.Should().Be(CameraPictureState.Connecting);
        sut.Picture.HasStill.Should().BeFalse();
        sut.CameraEmbedUrl.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivacyDeclaredAndOffOrNotDeclaredShowsTheStill(bool declared)
    {
        var detail = declared
            ? WithPrivacy(("camera.privacyShutter", false), ("camera.livestreamPrivacy", false))
            : Camera(AimCapabilities, AimState);
        var sut = await LoadedAsync(detail, advanced: false, new FakeSessionManager(), new SomeStill());
        await sut.Picture.StillLoaded;

        sut.Picture.ShowStill.Should().BeTrue();
        sut.CameraEmbedUrl.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task BasicShowsNoPanOrTiltAngleForAxesTheCameraCannotMove()
    {
        var caps = new[] { Number("camera.pan", "Pan", -170, 170, controllable: false), Number("camera.tilt", "Tilt", -15, 24, controllable: false), Number("camera.zoom", "Zoom", 0, 10) };
        var sut = await LoadedAsync(Camera(caps, AimState), advanced: false);

        var keys = sut.CameraGroups.SelectMany(group => group.Rows).Select(row => row.Key).ToList();
        keys.Should().NotContain(["camera.pan", "camera.tilt"]);
        keys.Should().Contain("camera.zoom");

        var advanced = await LoadedAsync(Camera(caps, AimState), advanced: true);
        advanced.CameraGroups.SelectMany(group => group.Rows).Select(row => row.Key).Should().Contain(["camera.pan", "camera.tilt"]);
    }

    [Fact]
    public async Task ACameraSheetStartsItsPictureConnectingOverTheStill()
    {
        var sut = await LoadedAsync(Camera(AimCapabilities, AimState), advanced: false, new FakeSessionManager(), new SomeStill());
        await sut.Picture.StillLoaded;

        sut.Picture.State.Should().Be(CameraPictureState.Connecting);
        sut.Picture.ShowStill.Should().BeTrue();
    }

    [Fact]
    public async Task ACameraSheetWithNoServerAddressCantPlayRatherThanConnectingForEver()
    {
        var sut = await LoadedAsync(Camera(AimCapabilities, AimState), advanced: false, new FakeSessionManager { BaseUrl = "" }, new SomeStill());

        sut.Picture.State.Should().Be(CameraPictureState.CantPlay);
        sut.Picture.CanRetry.Should().BeFalse();
    }

    [Fact]
    public async Task ASheetThatIsNotACameraHasNoPicture()
    {
        var light = Camera([Toggle("light.on", "Light")], new Dictionary<string, CanonicalCapabilityStateValue?>(), DeviceType.Light);

        var sut = await LoadedAsync(light, advanced: false, new FakeSessionManager(), new SomeStill());

        sut.Picture.State.Should().Be(CameraPictureState.Idle);
    }

    [Fact]
    public async Task LeavingTheSheetEndsThePicture()
    {
        var sut = await LoadedAsync(Camera(AimCapabilities, AimState), advanced: false, new FakeSessionManager(), new SomeStill());

        sut.Deactivate();

        sut.Picture.State.Should().Be(CameraPictureState.Idle);
    }
}
