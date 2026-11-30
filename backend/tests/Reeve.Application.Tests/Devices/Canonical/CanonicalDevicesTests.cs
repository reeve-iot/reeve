using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.ContractsCodegen;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.PluginAbstractions;

namespace Reeve.Application.Tests.Devices.Canonical;

public class CanonicalDevicesTests
{
    [Fact]
    public void EachRealDeviceTypeHasCorrespondingRecord()
    {
        var deviceTypeEnum = typeof(DeviceType);
        var canonicalNamespace = typeof(CanonicalDevice).Namespace!;
        var assemblyTypes = deviceTypeEnum.Assembly.GetTypes()
            .Where(t => t.Namespace == canonicalNamespace)
            .ToList();

        var realDeviceTypes = Enum.GetValues(typeof(DeviceType))
            .Cast<DeviceType>()
            .Where(dt => dt != DeviceType.Unknown)
            .ToList();

        foreach (var deviceType in realDeviceTypes)
        {
            var expectedTypeName = $"{deviceType}Device";
            var matchingType = assemblyTypes.FirstOrDefault(t =>
                t.Name == expectedTypeName &&
                typeof(CanonicalDevice).IsAssignableFrom(t));

            matchingType.Should()
                .NotBeNull($"Expected to find a record type named '{expectedTypeName}' " +
                    "in namespace Reeve.Contracts.Devices.Canonical that derives from CanonicalDevice");
        }
    }

    [Fact]
    public void OutletDeviceHasTypedChannelsWithPowerPerChannel()
    {
        var outletDeviceType = typeof(OutletDevice);
        outletDeviceType.Should().NotBeNull();

        var channelsProperty = outletDeviceType.GetProperty("Channels",
            BindingFlags.Public | BindingFlags.Instance);
        channelsProperty.Should()
            .NotBeNull("OutletDevice should have a Channels property");

        var channelsPropertyType = channelsProperty!.PropertyType;
        channelsPropertyType.IsGenericType.Should().BeTrue();
        var channelElementType = channelsPropertyType.GetGenericArguments().FirstOrDefault();
        channelElementType.Should()
            .Be(typeof(OutletChannel),
                "Channels property should be a collection of OutletChannel");

        var outletChannelType = typeof(OutletChannel);
        var isOnProperty = outletChannelType.GetProperty("IsOn",
            BindingFlags.Public | BindingFlags.Instance);
        isOnProperty.Should()
            .NotBeNull("OutletChannel should have an IsOn property");
        isOnProperty!.PropertyType.Should()
            .Be(typeof(bool), "IsOn should be a bool");

        var powerProperty = outletChannelType.GetProperty("Power",
            BindingFlags.Public | BindingFlags.Instance);
        powerProperty.Should()
            .NotBeNull("OutletChannel should have a Power property");
        var powerPropertyType = powerProperty!.PropertyType;
        powerPropertyType.Should()
            .Be(typeof(PowerSpec),
                "Power should be of type PowerSpec (nullable reference type)");

        typeof(PowerSpec).Should().NotBeNull();
    }

    [Fact]
    public void TokenCanonicalizationLockState()
    {
        var expectedTokens = new[] { "locked", "unlocked", "jammed", "unknown", "locking", "unlocking", "unlatched" };
        var actualTokens = LockStateTokens.All;

        actualTokens.Should()
            .BeEquivalentTo(expectedTokens,
                "lockState canonical tokens should be exactly {locked, unlocked, jammed, unknown, locking, unlocking, unlatched}");

        foreach (var token in actualTokens)
        {
            token.Should()
                .Be(token.ToLowerInvariant(),
                    $"Token '{token}' should be lowercase");
            AssertNoVendorTokens(token);
        }
    }

    [Fact]
    public void TokenCanonicalizationCoverState()
    {
        var expectedTokens = new[] { "open", "close", "stop", "opening", "closing" };
        var actualTokens = CoverStateTokens.All;

        actualTokens.Should()
            .BeEquivalentTo(expectedTokens,
                "cover.state canonical tokens should be {open, close, stop, opening, closing}");

        foreach (var token in actualTokens)
        {
            token.Should()
                .Be(token.ToLowerInvariant(),
                    $"Token '{token}' should be lowercase");
            AssertNoVendorTokens(token);
        }
    }

    private static IReadOnlyList<Type> DiscoverTokenSetTypes()
    {
        var tokenSetTypes = typeof(CanonicalDevice).Assembly
            .GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: true, IsSealed: true, IsPublic: true })
            .Where(t => t.Namespace == typeof(CanonicalDevice).Namespace)
            .Where(t => t.GetProperty("All", BindingFlags.Public | BindingFlags.Static)?.PropertyType
                        == typeof(IReadOnlyList<string>))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        tokenSetTypes.Should()
            .NotBeEmpty("the canonical namespace must expose token sets — an empty sweep is a silent pass");

        return tokenSetTypes;
    }

    [Fact]
    public void TokenSetHygiene_NoDuplicatesInAnyCapabilityTokenSet()
    {
        var tokenSetTypes = DiscoverTokenSetTypes();

        foreach (var tokenSetType in tokenSetTypes)
        {
            var allProperty = tokenSetType.GetProperty("All",
                BindingFlags.Public | BindingFlags.Static);
            allProperty.Should()
                .NotBeNull($"Token set {tokenSetType.Name} should have a public static All property");

            var tokenList = allProperty!.GetValue(null) as IReadOnlyList<string>;
            tokenList.Should()
                .NotBeNull($"All property of {tokenSetType.Name} should be IReadOnlyList<string>");

            var distinctCount = tokenList!.Distinct().Count();
            var totalCount = tokenList.Count;

            distinctCount.Should()
                .Be(totalCount,
                    $"Token set {tokenSetType.Name} should have no duplicate values " +
                    $"(found {totalCount} values, {distinctCount} distinct)");
        }
    }

    [Fact]
    public void AllTokenConstantsAreLowercaseAndVendorFree()
    {
        var tokenSetTypes = DiscoverTokenSetTypes();

        const BindingFlags publicStatic = BindingFlags.Public | BindingFlags.Static;
        var violations = new List<string>();

        foreach (var tokenSetType in tokenSetTypes)
        {
            var tokenConstants = tokenSetType
                .GetFields(publicStatic)
                .Where(f => f.FieldType == typeof(string))
                .Select(f => (Name: f.Name, Value: f.GetValue(null) as string))
                .Concat(tokenSetType
                    .GetProperties(publicStatic)
                    .Where(p => p.PropertyType == typeof(string) && p.GetMethod is not null)
                    .Select(p => (Name: p.Name, Value: p.GetValue(null) as string)))
                .ToList();

            tokenConstants.Should()
                .NotBeEmpty($"Token set {tokenSetType.Name} should have at least one token constant");

            foreach (var constant in tokenConstants)
            {
                var tokenValue = constant.Value;
                tokenValue.Should()
                    .NotBeNullOrEmpty($"Token constant {tokenSetType.Name}.{constant.Name} should not be empty");

                if (tokenValue != tokenValue!.ToLowerInvariant())
                {
                    violations.Add($"{tokenSetType.Name}.{constant.Name} = '{tokenValue}' (not lowercase)");
                }

                AssertNoVendorTokens(tokenValue);
            }
        }

        violations.Should().BeEquivalentTo(KnownLowercaseViolations,
            "every canonical token must be lowercase; a token value is part of the wire and storage contract, " +
            "so a NEW violation is a contract bug to fix at the source, and the existing ones are pinned " +
            "here deliberately rather than silently rewritten");
    }

    private static readonly string[] KnownLowercaseViolations = Array.Empty<string>();

    [Theory]
    [InlineData(DeviceType.Switch, 0)]
    [InlineData(DeviceType.Light, 1)]
    [InlineData(DeviceType.Outlet, 2)]
    [InlineData(DeviceType.Climate, 4)]
    public void DeviceType_persists_as_pinned_numeric_ordinal_via_storage_options(DeviceType deviceType, int expectedStoredInteger)
    {
        var json = JsonSerializer.Serialize(deviceType, CapabilityDescriptorSerialization.Options);
        json.Should().Be(
            expectedStoredInteger.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"DeviceType.{deviceType} is stored as the integer {expectedStoredInteger}; changing it would mis-decode persisted data");

        JsonSerializer.Deserialize<DeviceType>(
            expectedStoredInteger.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CapabilityDescriptorSerialization.Options)
            .Should().Be(deviceType, "a previously-persisted ordinal must still decode to the same DeviceType");
    }

    [Fact]
    public void Camera_is_appended_with_ordinal_20_and_Unknown_keeps_19()
    {
        ((int)DeviceType.Camera).Should().Be(20);
        ((int)DeviceType.Unknown).Should().Be(19);
    }

    [Fact]
    public void Camera_has_a_canonical_record()
    {
        var record = typeof(CanonicalDevice).Assembly.GetType(
            "Reeve.Contracts.Devices.Canonical.CameraDevice");
        record.Should().NotBeNull("every real DeviceType has exactly one canonical record");
    }

    [Fact]
    public void Camera_token_sets_are_lowercase_and_complete()
    {
        CameraStreamStateTokens.All.Should().Equal("idle", "streaming", "unavailable");
        TriStateAutoTokens.All.Should().Equal("on", "off", "auto");
        ThreeLevelAutoTokens.All.Should().Equal("auto", "low", "medium", "high");
        TwoWayTalkTokens.All.Should().Equal("none", "half_duplex", "full_duplex");

        foreach (var token in CameraStreamStateTokens.All
                     .Concat(TriStateAutoTokens.All)
                     .Concat(ThreeLevelAutoTokens.All)
                     .Concat(TwoWayTalkTokens.All))
        {
            token.Should().Be(token.ToLowerInvariant());
            token.Should().NotContain("-");
        }
    }

    private static void AssertNoVendorTokens(string token)
    {
        token.Should()
            .NotContain("ON",
                $"Token '{token}' should not contain uppercase 'ON' substring (is vendor vocabulary)");
        token.Should()
            .NotContain("OFF",
                $"Token '{token}' should not contain uppercase 'OFF' substring (is vendor vocabulary)");
        token.Should()
            .NotContain("LOCK",
                $"Token '{token}' should not contain uppercase 'LOCK' substring (is vendor vocabulary)");
        token.Should()
            .NotBe("1", "Token should not be exactly '1' (vendor numeric token)");
        token.Should()
            .NotBe("0", "Token should not be exactly '0' (vendor numeric token)");
    }

    [Fact]
    public void Camera_catalog_has_the_expected_31_keys_and_no_url_capability()
    {
        var keys = CanonicalCapabilityCatalog.Camera.Select(c => c.Key).ToArray();

        keys.Should().HaveCount(31);
        keys.Should().Contain(new[]
        {
            "camera.streamState", "camera.motion", "camera.motionDetection", "camera.motionSensitivity",
            "camera.privacyShutter", "camera.livestreamPrivacy", "camera.recordingPrivacy",
            "camera.recording", "camera.snapshotRecording",
            "camera.nightVision", "camera.nightVisionIllumination", "camera.hdrMode",
            "camera.imageFlipHorizontal", "camera.imageFlipVertical", "camera.imageRotation",
            "camera.frameRate",
            "camera.pan", "camera.tilt", "camera.zoom", "camera.ptzPreset", "camera.ptzMoving",
            "camera.microphoneMuted", "camera.microphoneVolume", "camera.microphoneAgc",
            "camera.speakerMuted", "camera.speakerVolume", "camera.twoWayTalk",
            "camera.statusLight", "camera.statusLightBrightness",
            "camera.chimeEnabled", "camera.chimeSound",
        });

        keys.Should().NotContain(k => k.Contains("url", StringComparison.OrdinalIgnoreCase));
        keys.Should().NotContain(k => k.Contains("token", StringComparison.OrdinalIgnoreCase));
        keys.Should().NotContain(k => k.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Camera_frameRate_carries_the_fps_unit()
    {
        CanonicalCapabilityCatalog.Camera
            .Single(c => c.Key == "camera.frameRate").Unit.Should().Be("fps");
    }

    [Fact]
    public void Camera_statusLightBrightness_is_a_three_level_enum_not_a_percentage()
    {
        var descriptor = CanonicalCapabilityCatalog.Camera
            .Single(c => c.Key == "camera.statusLightBrightness");

        descriptor.Kind.Should().Be(CapabilityKind.Enum);
        descriptor.AllowedTokens.Should().Equal("auto", "low", "medium", "high");
        descriptor.Unit.Should().BeNull("a three-level enum carries no unit");
        descriptor.Min.Should().BeNull("a three-level enum has no numeric range");
        descriptor.Max.Should().BeNull("a three-level enum has no numeric range");
    }

    [Fact]
    public void DiscoveredCameraDevice_round_trips_through_the_polymorphic_discriminator()
    {
        TypedDiscoveredDevice device = new DiscoveredCameraDevice(
            SourceId: "cam-1", FriendlyName: "Front door", SourceTopic: null,
            StreamState: new DiscoveredEnumFeature(
                "streamState", "Stream state", false, CameraStreamStateTokens.All),
            Motion: new DiscoveredToggleFeature("motion", "Motion", false));

        var json = JsonSerializer.Serialize(device);
        json.Should().Contain("\"camera\"");

        var back = JsonSerializer.Deserialize<TypedDiscoveredDevice>(json);
        back.Should().BeOfType<DiscoveredCameraDevice>();
        back!.SourceId.Should().Be("cam-1");
    }

    [Fact]
    public void Camera_event_tokens_are_in_the_closed_known_set()
    {
        DeviceEventTypeTokens.KnownTypes.Should().Contain(new[]
        {
            "camera.objectDetected",
            "camera.zoneStopped",
            "camera.doorbellPressed",
            "camera.chimePlayed",
            "camera.plateRecognized",
            "camera.soundDetected",
        });
        DeviceEventTypeTokens.All.Should().Contain(DeviceEventTypeTokens.KnownTypes);
        DeviceEventTypeTokens.All.Should().Contain(DeviceEventTypeTokens.Raw);
        DeviceEventTypeTokens.All.Should().NotContain("camera.speechTranscribed",
            "speech transcription was withdrawn from the vocabulary; a source offering it must be refused, "
            + "and the owner refuses on membership of this set alone");
    }

    [Fact]
    public void Camera_event_payload_carries_detection_detail()
    {
        var payload = new DeviceEventPayload(
            ObjectClass: "person", Zone: "driveway", Confidence: 0.87, ChimeSound: null);

        payload.ObjectClass.Should().Be("person");
        payload.Zone.Should().Be("driveway");
        payload.Confidence.Should().Be(0.87);
        payload.ButtonIndex.Should().BeNull("the existing members keep their defaults");
    }

    [Fact]
    public void A_recognised_plate_rides_the_same_payload_without_moving_the_constructor()
    {
        var payload = new DeviceEventPayload(Zone: "gate")
        {
            EventId = "1755012345.123456-abcdef",
            Plate = "WX12345",
            PlateScore = 0.81,
        };

        payload.Plate.Should().Be("WX12345");
        payload.PlateScore.Should().Be(0.81);
        payload.EventId.Should().Be("1755012345.123456-abcdef");
        payload.Zone.Should().Be("gate");
        payload.ObjectClass.Should().BeNull("a plate event says nothing about an object class");

        typeof(DeviceEventPayload).GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.Name)
            .Should().NotContain(new[] { "EventId", "Plate", "PlateScore" },
                "a new primary-constructor parameter deletes the old constructor from the assembly, "
                + "and every already-published plugin bound to it throws MissingMethodException at runtime");
    }
}

public class CanonicalGeneratorTests
{
    private static readonly IReadOnlyList<DeviceType> RealDeviceTypes =
        Enum.GetValues<DeviceType>().Where(dt => dt != DeviceType.Unknown).ToList();

    [Fact]
    public void CatalogHasNonEmptyEntryForEachRealDeviceType_AndNoneForUnknown()
    {
        CanonicalCapabilityCatalog.All.Should().NotContainKey(DeviceType.Unknown,
            "Unknown has no canonical record and must not appear in the generated catalog");

        foreach (var deviceType in RealDeviceTypes)
        {
            CanonicalCapabilityCatalog.All.Should().ContainKey(deviceType,
                $"the generator must produce a catalog entry for {deviceType}");

            CanonicalCapabilityCatalog.All[deviceType].Should().NotBeEmpty(
                $"the catalog entry for {deviceType} must have at least one capability descriptor");
        }
    }

    [Fact]
    public void EveryNumberEntryInCatalogHasNonNullUnit()
    {
        var violations = new List<string>();
        foreach (var (deviceType, descriptors) in CanonicalCapabilityCatalog.All)
        {
            foreach (var d in descriptors.Where(d => d.Kind == CapabilityKind.Number))
            {
                if (d.Unit is null)
                {
                    violations.Add($"{deviceType} / {d.Key}: Unit is null");
                }
            }
        }

        violations.Should().BeEmpty(
            "every Number capability in the generated catalog must have a non-null Unit " +
            "(the generator reads [CanonicalUnit] from the model; missing Unit means the attribute was not found)");
    }

    [Fact]
    public void EveryEnumEntryInCatalogHasNonEmptyAllowedTokens()
    {
        var violations = new List<string>();
        foreach (var (deviceType, descriptors) in CanonicalCapabilityCatalog.All)
        {
            foreach (var d in descriptors.Where(d => d.Kind == CapabilityKind.Enum))
            {
                if (d.AllowedTokens is null || d.AllowedTokens.Count == 0)
                {
                    violations.Add($"{deviceType} / {d.Key}: AllowedTokens is null or empty");
                }
            }
        }

        violations.Should().BeEmpty(
            "every Enum capability in the generated catalog must have a non-empty AllowedTokens " +
            "(the generator reads [CanonicalEnum] + *.All; missing tokens means attribute or All read failed)");
    }

    private static CanonicalCapabilityDescriptor FindDescriptor(DeviceType deviceType, string key) =>
        CanonicalCapabilityCatalog.All[deviceType].First(d => d.Key == key);

    [Fact]
    public void LightCapabilityKindMappingSpotCheck()
    {
        FindDescriptor(DeviceType.Light, "light.isOn").Kind.Should().Be(CapabilityKind.Toggle,
            "light.isOn is a bool → Toggle");

        var brightness = FindDescriptor(DeviceType.Light, "light.brightness");
        brightness.Kind.Should().Be(CapabilityKind.Number, "light.brightness is a numeric capability");
        brightness.Unit.Should().Be(CanonicalUnits.Percent, "light.brightness uses the percent unit");
        brightness.Min.Should().Be(0d, "light.brightness minimum is 0");
        brightness.Max.Should().Be(100d, "light.brightness maximum is 100");

        FindDescriptor(DeviceType.Light, "light.color").Kind.Should().Be(CapabilityKind.Color,
            "light.color is ColorValue → Color");

        FindDescriptor(DeviceType.Light, "light.effect").Kind.Should().Be(CapabilityKind.OpenEnum,
            "light.effect is [CanonicalOpenEnum] → OpenEnum");
    }

    [Fact]
    public void LockStateIsEnumWithCorrectTokens()
    {
        var d = FindDescriptor(DeviceType.Lock, "lock.lockState");
        d.Kind.Should().Be(CapabilityKind.Enum, "lock.lockState carries [CanonicalEnum] → Enum");
        d.AllowedTokens.Should().NotBeNull().And.ContainInOrder(LockStateTokens.All,
            "generated AllowedTokens for lock.lockState must equal LockStateTokens.All in order");
    }

    [Fact]
    public void CoverStateIsEnumWithCorrectTokens()
    {
        var d = FindDescriptor(DeviceType.Cover, "cover.state");
        d.Kind.Should().Be(CapabilityKind.Enum, "cover.state carries [CanonicalEnum] → Enum");
        d.AllowedTokens.Should().NotBeNull().And.ContainInOrder(CoverStateTokens.All,
            "generated AllowedTokens for cover.state must equal CoverStateTokens.All in order");
    }

    [Fact]
    public void OutletChannelsAndPowerEnergySpotCheck()
    {
        FindDescriptor(DeviceType.Outlet, "outlet.channels").Kind.Should().Be(CapabilityKind.Channel,
            "outlet.channels is IReadOnlyList<OutletChannel> → Channel (single entry, not per-index)");

        var energy = FindDescriptor(DeviceType.Outlet, "outlet.power.energy");
        energy.Kind.Should().Be(CapabilityKind.Number, "outlet.power.energy is a Number");
        energy.Unit.Should().Be(CanonicalUnits.WattHour, "outlet.power.energy uses watt_hour unit");
    }

    [Fact]
    public void ClimateTargetTemperatureHasCelsiusAndNoRange()
    {
        var d = FindDescriptor(DeviceType.Climate, "climate.targetTemperature");
        d.Kind.Should().Be(CapabilityKind.Number, "climate.targetTemperature is a Number");
        d.Unit.Should().Be(CanonicalUnits.Celsius, "climate.targetTemperature uses celsius unit");
        d.Min.Should().BeNull(
            "climate.targetTemperature has no [Range] in the model → no min in generated output");
        d.Max.Should().BeNull(
            "climate.targetTemperature has no [Range] in the model → no max in generated output");
    }

    [Fact]
    public void CoverTiltAngleHasDegreeAndRange()
    {
        var d = FindDescriptor(DeviceType.Cover, "cover.tiltAngle");
        d.Kind.Should().Be(CapabilityKind.Number, "cover.tiltAngle is a Number");
        d.Unit.Should().Be(CanonicalUnits.Degree, "cover.tiltAngle uses degree unit");
        d.Min.Should().Be(0d, "cover.tiltAngle minimum is 0");
        d.Max.Should().Be(360d, "cover.tiltAngle maximum is 360");
    }

    [Fact]
    public void SensorLinkQualityHasLqiAndRange()
    {
        var d = FindDescriptor(DeviceType.Sensor, "sensor.linkQuality");
        d.Kind.Should().Be(CapabilityKind.Number, "sensor.linkQuality is a Number");
        d.Unit.Should().Be(CanonicalUnits.LinkQuality, "sensor.linkQuality uses lqi unit");
        d.Min.Should().Be(0d, "sensor.linkQuality minimum is 0");
        d.Max.Should().Be(255d, "sensor.linkQuality maximum is 255");
    }

    [Fact]
    public void EnumFidelity_AllAnnotatedMembersHaveMatchingAllowedTokensInCatalog()
    {
        var violations = new List<string>();

        foreach (var deviceType in RealDeviceTypes)
        {
            var recordType = typeof(CanonicalDevice).Assembly.GetType(
                $"{typeof(CanonicalDevice).Namespace}.{deviceType}Device")!;

            var ctor = recordType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .OrderByDescending(c => c.GetParameters().Length)
                .First();

            foreach (var param in ctor.GetParameters())
            {
                var prop = recordType.GetProperty(param.Name!, BindingFlags.Public | BindingFlags.Instance);
                if (prop is null || prop.DeclaringType == typeof(CanonicalDevice))
                {
                    continue;
                }

                var enumAttr = prop.GetCustomAttribute<CanonicalEnumAttribute>(inherit: false);
                if (enumAttr is null)
                {
                    continue;
                }

                var allProp = enumAttr.TokensType.GetProperty("All",
                    BindingFlags.Public | BindingFlags.Static)!;
                var expectedTokens = (IReadOnlyList<string>)allProp.GetValue(null)!;

                var camelKey = deviceType.ToString().ToLowerInvariant() + "." +
                    char.ToLowerInvariant(prop.Name[0]) + prop.Name[1..];
                var catalogEntry = CanonicalCapabilityCatalog.All[deviceType]
                    .FirstOrDefault(d => d.Key == camelKey);

                if (catalogEntry is null)
                {
                    violations.Add(
                        $"{deviceType}.{prop.Name}: annotated with [CanonicalEnum({enumAttr.TokensType.Name})] " +
                        $"but no catalog entry found for key '{camelKey}'");
                    continue;
                }

                if (catalogEntry.Kind != CapabilityKind.Enum)
                {
                    violations.Add(
                        $"{camelKey}: kind is {catalogEntry.Kind} but expected Enum " +
                        $"(member carries [CanonicalEnum])");
                    continue;
                }

                if (catalogEntry.AllowedTokens is null)
                {
                    violations.Add($"{camelKey}: AllowedTokens is null in catalog");
                    continue;
                }

                if (!catalogEntry.AllowedTokens.SequenceEqual(expectedTokens))
                {
                    violations.Add(
                        $"{camelKey}: AllowedTokens mismatch. " +
                        $"Expected [{string.Join(", ", expectedTokens)}] " +
                        $"but got [{string.Join(", ", catalogEntry.AllowedTokens)}]");
                }
            }
        }

        violations.Should().BeEmpty(
            "every [CanonicalEnum]-annotated capability member must have its token class's All " +
            "reflected order-preserved in the generated catalog");
    }

    [Theory]
    [InlineData("sensor.occupancyDetected")]
    [InlineData("sensor.presenceDetected")]
    [InlineData("sensor.leakDetected")]
    [InlineData("sensor.vibrationDetected")]
    [InlineData("sensor.tamperDetected")]
    [InlineData("sensor.gasDetected")]
    [InlineData("sensor.contactOpen")]
    public void SensorBinaryCapability_IsPresentInCatalogAsToggle(string key)
    {
        CanonicalCapabilityCatalog.All.Should().ContainKey(DeviceType.Sensor,
            "Sensor must have a catalog entry");

        var sensorDescriptors = CanonicalCapabilityCatalog.All[DeviceType.Sensor];

        sensorDescriptors.Should().Contain(d => d.Key == key,
            $"the generated catalog must include {key}");

        var descriptor = sensorDescriptors.First(d => d.Key == key);
        descriptor.Kind.Should().Be(CapabilityKind.Toggle,
            $"{key} is a binary detection capability → Toggle kind");
    }

    [Theory]
    [InlineData("sensor.co2",              "ppm")]
    [InlineData("sensor.voc",              "microgram_per_cubic_meter")]
    [InlineData("sensor.pm1",              "microgram_per_cubic_meter")]
    [InlineData("sensor.pm25",             "microgram_per_cubic_meter")]
    [InlineData("sensor.pm10",             "microgram_per_cubic_meter")]
    [InlineData("sensor.formaldehyde",     "microgram_per_cubic_meter")]
    [InlineData("sensor.airQualityIndex",  "index")]
    [InlineData("sensor.soilMoisture",     "percent")]
    [InlineData("sensor.noise",            "decibel")]
    [InlineData("sensor.uvIndex",          "index")]
    [InlineData("sensor.power",            "watt")]
    [InlineData("sensor.energy",           "watt_hour")]
    [InlineData("sensor.voltage",          "volt")]
    [InlineData("sensor.current",          "ampere")]
    [InlineData("sensor.flow",             "cubic_meter_per_hour")]
    [InlineData("sensor.carbonMonoxide",   "ppm")]
    [InlineData("sensor.nitrogenDioxide",  "microgram_per_cubic_meter")]
    [InlineData("sensor.ozone",            "microgram_per_cubic_meter")]
    [InlineData("sensor.radon",            "becquerel_per_cubic_meter")]
    public void SensorNumericCapability_IsPresentInCatalogAsNumberWithExpectedUnit(
        string key, string expectedUnit)
    {
        CanonicalCapabilityCatalog.All.Should().ContainKey(DeviceType.Sensor,
            "Sensor must have a catalog entry");

        var sensorDescriptors = CanonicalCapabilityCatalog.All[DeviceType.Sensor];

        sensorDescriptors.Should().Contain(d => d.Key == key,
            $"the generated catalog must include {key}");

        var descriptor = sensorDescriptors.First(d => d.Key == key);
        descriptor.Kind.Should().Be(CapabilityKind.Number,
            $"{key} is a numeric sensor capability → Number kind");
        descriptor.Unit.Should().Be(expectedUnit,
            $"{key} must carry unit '{expectedUnit}' (the canonical unit from the spec table)");
    }

    [Theory]
    [InlineData("smokecodetector.smokeDetected", CapabilityKind.Toggle)]
    [InlineData("smokecodetector.coDetected",    CapabilityKind.Toggle)]
    [InlineData("smokecodetector.coPpm",         CapabilityKind.Number)]
    [InlineData("smokecodetector.endOfLife",     CapabilityKind.Toggle)]
    [InlineData("smokecodetector.faultDetected", CapabilityKind.Toggle)]
    [InlineData("smokecodetector.muted",         CapabilityKind.Toggle)]
    [InlineData("smokecodetector.sensitivity",   CapabilityKind.Enum)]
    [InlineData("smokecodetector.alarmState",    CapabilityKind.Enum)]
    public void SmokeCoDetectorCapability_IsPresentInCatalogWithCorrectKind(
        string key, CapabilityKind expectedKind)
    {
        CanonicalCapabilityCatalog.All.Should().ContainKey(DeviceType.SmokeCoDetector,
            "SmokeCoDetector must have a catalog entry");

        var descriptors = CanonicalCapabilityCatalog.All[DeviceType.SmokeCoDetector];

        descriptors.Should().Contain(d => d.Key == key,
            $"the generated catalog must include {key}");

        descriptors.First(d => d.Key == key).Kind.Should().Be(expectedKind,
            $"{key} must have kind {expectedKind}");
    }

    [Theory]
    [InlineData(DeviceType.SmokeCoDetector, "smokecodetector.sensitivity", new[] { "low", "standard", "high" })]
    [InlineData(DeviceType.SmokeCoDetector, "smokecodetector.alarmState",  new[] { "normal", "warning", "critical" })]
    public void EnumCapability_HasCorrectAllowedTokens(
        DeviceType deviceType, string key, string[] expectedTokens)
    {
        var descriptors = CanonicalCapabilityCatalog.All[deviceType];
        var descriptor = descriptors.First(d => d.Key == key);

        descriptor.Kind.Should().Be(CapabilityKind.Enum, $"{key} carries [CanonicalEnum] → Enum kind");
        descriptor.AllowedTokens.Should().NotBeNullOrEmpty($"{key} must have a non-empty AllowedTokens list");
        descriptor.AllowedTokens.Should().ContainInOrder(expectedTokens,
            $"{key} AllowedTokens must be exactly {string.Join(", ", expectedTokens)} in order");
    }

    [Fact]
    public void TwoGenerateRunsProduceBytIdenticalOutput()
    {
        var firstCatalog = CanonicalModel.BuildCatalog();
        var first = (Backend: BackendEmitter.Emit(firstCatalog), Frontend: FrontendEmitter.Emit(firstCatalog));

        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pl-PL");
        (string Backend, string Frontend) second;
        try
        {
            var secondCatalog = CanonicalModel.BuildCatalog();
            second = (BackendEmitter.Emit(secondCatalog), FrontendEmitter.Emit(secondCatalog));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        second.Backend.Should().Be(first.Backend,
            "two generate runs must produce identical backend output (ordering and InvariantCulture formatting must be stable)");
        second.Frontend.Should().Be(first.Frontend,
            "two generate runs must produce identical frontend output (ordering and InvariantCulture formatting must be stable)");
    }
}

public class CanonicalEnumWireFormatTests
{
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void DeviceType_serialises_as_its_member_name_string_on_the_wire()
    {
        JsonSerializer.Serialize(DeviceType.Light, WireOptions).Should().Be("\"Light\"");
        JsonSerializer.Serialize(DeviceType.Switch, WireOptions).Should().Be("\"Switch\"");
        JsonSerializer.Serialize(DeviceType.Climate, WireOptions).Should().Be("\"Climate\"");
        JsonSerializer.Serialize(DeviceType.Unknown, WireOptions).Should().Be("\"Unknown\"");
    }

    [Fact]
    public void DeviceType_round_trips_from_the_string_wire_form()
    {
        JsonSerializer.Deserialize<DeviceType>("\"Lock\"", WireOptions).Should().Be(DeviceType.Lock);
        JsonSerializer.Deserialize<DeviceType>("\"SmokeCoDetector\"", WireOptions)
            .Should().Be(DeviceType.SmokeCoDetector);
    }

    [Fact]
    public void CapabilityKind_serialises_as_its_member_name_string_on_the_wire()
    {
        JsonSerializer.Serialize(CapabilityKind.Toggle, WireOptions).Should().Be("\"Toggle\"");
        JsonSerializer.Serialize(CapabilityKind.Number, WireOptions).Should().Be("\"Number\"");
        JsonSerializer.Serialize(CapabilityKind.Enum, WireOptions).Should().Be("\"Enum\"");
        JsonSerializer.Serialize(CapabilityKind.Channel, WireOptions).Should().Be("\"Channel\"");
    }

    [Fact]
    public void CapabilityKind_round_trips_from_the_string_wire_form()
    {
        JsonSerializer.Deserialize<CapabilityKind>("\"Color\"", WireOptions).Should().Be(CapabilityKind.Color);
        JsonSerializer.Deserialize<CapabilityKind>("\"Text\"", WireOptions).Should().Be(CapabilityKind.Text);
    }

    [Fact]
    public void Canonical_command_request_carries_string_deviceType_and_kind_on_the_wire()
    {
        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            new[] { DeviceCommandValue.Number("light.brightness", 42) });

        var json = JsonSerializer.Serialize(request, WireOptions);
        using (var doc = JsonDocument.Parse(json))
        {
            doc.RootElement.GetProperty("deviceType").GetString().Should().Be("Light");
            doc.RootElement.GetProperty("values")[0].GetProperty("kind").GetString().Should().Be("Number");
        }

        var roundTripped = JsonSerializer.Deserialize<CanonicalDeviceCommandRequest>(json, WireOptions)!;
        roundTripped.DeviceType.Should().Be(DeviceType.Light);
        roundTripped.Values[0].Kind.Should().Be(CapabilityKind.Number);
    }

    [Fact]
    public void Storage_options_keep_the_discriminators_numeric_so_DB_columns_are_unchanged()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Light,
            new[] { new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, Label: "Is on") });

        var json = JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);
        using (var doc = JsonDocument.Parse(json))
        {
            doc.RootElement.GetProperty("deviceType").ValueKind.Should().Be(JsonValueKind.Number);
            doc.RootElement.GetProperty("deviceType").GetInt32().Should().Be((int)DeviceType.Light);
            doc.RootElement.GetProperty("capabilities")[0].GetProperty("kind").ValueKind
                .Should().Be(JsonValueKind.Number);
            doc.RootElement.GetProperty("capabilities")[0].GetProperty("kind").GetInt32()
                .Should().Be((int)CapabilityKind.Toggle);
        }

        var back = JsonSerializer.Deserialize<CapabilityAvailabilityDescriptor>(
            json, CapabilityDescriptorSerialization.Options)!;
        back.DeviceType.Should().Be(DeviceType.Light);
        back.Capabilities[0].Kind.Should().Be(CapabilityKind.Toggle);
    }

    [Fact]
    public void Storage_reader_also_tolerates_the_string_form_so_a_string_emitted_descriptor_still_loads()
    {
        const string stringForm =
            """{"deviceType":"Light","capabilities":[{"key":"light.isOn","kind":"Toggle","controllable":true,"label":"Is on"}]}""";

        var parsed = JsonSerializer.Deserialize<CapabilityAvailabilityDescriptor>(
            stringForm, CapabilityDescriptorSerialization.Options)!;
        parsed.DeviceType.Should().Be(DeviceType.Light);
        parsed.Capabilities[0].Kind.Should().Be(CapabilityKind.Toggle);
    }

    [Theory]
    [InlineData(ColorModel.Rgb, 0)]
    [InlineData(ColorModel.HueSaturation, 1)]
    [InlineData(ColorModel.Xy, 2)]
    public void ColorModel_persists_as_pinned_numeric_ordinal_via_cast(ColorModel colorModel, int expectedStoredInteger)
    {
        var json = JsonSerializer.Serialize(colorModel);
        json.Should().Be(
            expectedStoredInteger.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"ColorModel.{colorModel} is stored as the integer {expectedStoredInteger}; changing it would mis-decode persisted scene actions");

        JsonSerializer.Deserialize<ColorModel>(
            expectedStoredInteger.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Should().Be(colorModel, "a previously-persisted ordinal must still decode to the same ColorModel");
    }
}
