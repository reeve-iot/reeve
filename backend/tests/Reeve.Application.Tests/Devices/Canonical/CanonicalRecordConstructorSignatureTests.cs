using System.Reflection;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CanonicalRecordConstructorSignatureTests
{
    private static readonly Dictionary<string, string[]> FrozenSignature = new(StringComparer.Ordinal)
    {
        ["AlarmControlPanelDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String State", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["ButtonChannel"] = ["Int32 Index", "String Label"],
        ["CameraDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String StreamState", "Boolean? Motion", "Boolean? MotionDetection", "Int32? MotionSensitivity", "Boolean? PrivacyShutter", "Boolean? LivestreamPrivacy", "Boolean? RecordingPrivacy", "Boolean? Recording", "Boolean? SnapshotRecording", "String NightVision", "String NightVisionIllumination", "Boolean? HdrMode", "Boolean? ImageFlipHorizontal", "Boolean? ImageFlipVertical", "Int32? ImageRotation", "Double? FrameRate", "Double? Pan", "Double? Tilt", "Int32? Zoom", "String PtzPreset", "Boolean? PtzMoving", "Boolean? MicrophoneMuted", "Int32? MicrophoneVolume", "Boolean? MicrophoneAgc", "Boolean? SpeakerMuted", "Int32? SpeakerVolume", "String TwoWayTalk", "Boolean? StatusLight", "String StatusLightBrightness", "Boolean? ChimeEnabled", "String ChimeSound", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["CanonicalCapabilityDescriptor"] = ["String Key", "CapabilityKind Kind", "String Label", "String Unit", "Double? Min", "Double? Max", "Double? Step", "IReadOnlyList<String> AllowedTokens"],
        ["CanonicalCapabilityStateValue"] = ["CapabilityKind Kind", "Boolean? Toggle", "Double? Number", "String Text", "ColorValue Color"],
        ["CanonicalDeviceCommandRequest"] = ["DeviceType DeviceType", "IReadOnlyList<DeviceCommandValue> Values"],
        ["CanonicalUnmappedProperty"] = ["String Key", "UnmappedPropertyValueType ValueType", "String CurrentValue", "String DisplayName", "IReadOnlyList<String> AllowedValues", "Boolean Writable", "String Unit", "String Description"],
        ["CapabilityAvailability"] = ["String Key", "CapabilityKind Kind", "Boolean Controllable", "String Label", "IReadOnlyList<String> AllowedTokens", "String Unit", "Double? Min", "Double? Max", "Double? Step", "IReadOnlyList<ChannelLabel> ChannelLabels", "Boolean IsCritical"],
        ["CapabilityAvailabilityDescriptor"] = ["DeviceType DeviceType", "IReadOnlyList<CapabilityAvailability> Capabilities"],
        ["CapabilityOption"] = ["String Token", "String SourceId", "IReadOnlyList<String> Semantics"],
        ["ChannelDeclaration"] = ["Int32 Number", "String SourceId", "String Label", "Boolean Controllable"],
        ["ChannelLabel"] = ["Int32 Index", "String Label"],
        ["ClimateDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Double? CurrentTemperature", "Double? TargetTemperature", "Double? SetpointMin", "Double? SetpointMax", "String Mode", "String RunningState", "Double? LocalTemperatureCalibration", "String Preset", "Double? Position", "Boolean? BatteryLow", "String WorkdaysSchedule", "String HolidaysSchedule", "String ChildLock", "String AwayMode", "String AutoLock", "String WindowDetection", "Double? EcoTemperature", "Double? ComfortTemperature", "Double? AwayPresetTemperature", "Double? BoostTime", "Double? AwayPresetDays", "String Week", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Double? HeatingSetpoint", "Double? CoolingSetpoint", "Double? CurrentHumidity", "Double? TargetHumidity", "String FanMode", "String SwingMode", "String SwingHorizontalMode", "Double? BatteryLevel"],
        ["ColorValue"] = ["Byte Red", "Byte Green", "Byte Blue", "ColorModel Model", "Double? Hue", "Double? Saturation", "Double? X", "Double? Y", "Byte? White", "Byte? WarmWhite", "Byte? ColdWhite"],
        ["CoordinatorDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String FirmwareVersion", "String NetworkChannel", "String NetworkAddress", "Int32? PairedDeviceCount", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["CoverDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Int32? Position", "String State", "Boolean? Moving", "Int32? TiltAngle", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Int32? TiltPercent", "String DeviceClass"],
        ["DeviceCommand"] = ["DeviceType DeviceType", "IReadOnlyList<DeviceCommandValue> Values"],
        ["DeviceCommandValue"] = ["String Key", "CapabilityKind Kind", "Boolean? BoolValue", "String TokenValue", "Double? NumberValue", "String TextValue", "ColorValue ColorValue"],
        ["FanDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean IsOn", "String FanMode", "Boolean? Oscillating", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Int32? Percent", "String PresetMode", "String Direction"],
        ["GasDetectorDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean? GasDetected", "Double? GasConcentration", "Boolean? TestMode", "Double? BatteryLevel", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Boolean? EndOfLife", "Boolean? FaultDetected", "Boolean? Muted", "String Sensitivity", "String AlarmState"],
        ["HumidifierDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean IsOn", "Double? CurrentHumidity", "Int32? TargetHumidity", "String Mode", "String DeviceClass", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["LightDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean IsOn", "Int32? Brightness", "Int32? ColorTemperature", "ColorValue Color", "String Effect", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Double? Transition", "String ColorMode"],
        ["LockDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String LockState", "Double? BatteryLevel", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "String DoorState", "String ChangedBy"],
        ["MediaPlayerDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String State", "Int32? Volume", "Boolean? IsMuted", "String Source", "String SoundMode", "String MediaTitle", "String MediaArtist", "String Command", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Double? Position", "Double? Duration"],
        ["ChannelMemberDeclaration"] = ["String Member", "Boolean Controllable", "Double? Min", "Double? Max", "Double? Step", "IReadOnlyList<String> AllowedTokens"],
        ["ApplianceChannel"] = ["Int32 Index", "String Label"],
        ["OutletChannel"] = ["Int32 Index", "Boolean IsOn", "PowerSpec Power", "String Label"],
        ["OutletDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "IReadOnlyList<OutletChannel> Channels", "PowerSpec Power", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Boolean? Backlight", "String PowerOnBehavior", "String ChildLock", "String IndicatorMode"],
        ["PowerSpec"] = ["Double? Power", "Double? Energy", "Double? Voltage", "Double? Current"],
        ["SceneControllerDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Double? BatteryLevel", "Boolean? BatteryLow", "IReadOnlyList<ButtonChannel> Buttons"],
        ["SensorDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Double? Temperature", "Double? Humidity", "Double? Illuminance", "Double? Pressure", "Boolean? MotionDetected", "Double? BatteryLevel", "Boolean? BatteryLow", "Int32? LinkQuality", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Boolean? ContactOpen", "Double? Co2", "Double? Voc", "Double? Pm1", "Double? Pm25", "Double? Pm10", "Double? Formaldehyde", "Double? AirQualityIndex", "Double? SoilMoisture", "Double? Noise", "Double? UvIndex", "Double? Power", "Double? Energy", "Double? Voltage", "Double? Current", "Boolean? OccupancyDetected", "Boolean? PresenceDetected", "Boolean? LeakDetected", "Boolean? VibrationDetected", "Boolean? TamperDetected", "Boolean? GasDetected"],
        ["ApplianceDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String DeviceClass", "String OperationalState", "String Command", "String Mode", "String Phase", "Int32? RemainingTime", "String Error", "Boolean? IsOn", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["AirPurifierDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean IsOn", "String FanMode", "Boolean? Oscillating", "Int32? Percent", "String PresetMode", "String Direction", "Double? Temperature", "Double? Humidity", "Double? Co2", "Double? Voc", "Double? Pm1", "Double? Pm25", "Double? Pm10", "Double? Formaldehyde", "Double? AirQualityIndex", "String AirQuality", "Double? HepaFilterLife", "Double? CarbonFilterLife", "String HepaFilterChange", "String CarbonFilterChange", "String Command", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["EvChargerDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String State", "Boolean? ChargingEnabled", "Double? MaximumChargeCurrent", "Double? CircuitCapacity", "Double? SessionEnergy", "Int32? SessionDuration", "Double? Power", "Double? Energy", "String Mode", "String Fault", "Double? StateOfCharge", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["ChimeDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String Command", "String Sound", "Boolean? Enabled", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["SirenDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean IsOn", "String Tone", "Int32? Volume", "Int32? Duration", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Boolean? Strobe"],
        ["SmokeCoDetectorDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean? SmokeDetected", "Boolean? CoDetected", "Double? CoPpm", "Boolean? TestMode", "Double? BatteryLevel", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "Boolean? EndOfLife", "Boolean? FaultDetected", "Boolean? Muted", "String Sensitivity", "String AlarmState"],
        ["SwitchChannel"] = ["Int32 Index", "Boolean IsOn", "String Label"],
        ["SwitchDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "IReadOnlyList<SwitchChannel> Channels", "Boolean? Backlight", "String PowerOnBehavior", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties", "String ChildLock", "String IndicatorMode"],
        ["VacuumDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "String Activity", "String Command", "String FanSpeed", "Double? BatteryLevel", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["ValveDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean IsOpen", "String State", "Int32? Position", "Boolean? BatteryLow", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
        ["WaterHeaterDevice"] = ["Guid Id", "String SourceId", "String FriendlyName", "Boolean Online", "DateTimeOffset? LastUpdateUtc", "Boolean IsOn", "Double? CurrentTemperature", "Double? TargetTemperature", "String Mode", "Boolean? AwayMode", "IReadOnlyList<CanonicalUnmappedProperty> UnmappedProperties"],
    };

    public static TheoryData<string> RecordNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in FrozenSignature.Keys.OrderBy(n => n, StringComparer.Ordinal))
        {
            data.Add(name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RecordNames))]
    public void The_primary_constructor_of_a_canonical_record_never_changes(string recordName)
    {
        var type = CanonicalRecords().Single(t => t.Name == recordName);

        PrimaryConstructorSignature(type).Should().Equal(FrozenSignature[recordName],
            $"a released plugin binds to {recordName}'s exact constructor — parameters may not be added, removed, " +
            "reordered or retyped. A new member goes on an init-only property, which is invisible to a caller.");
    }

    private static readonly Dictionary<string, string[]> FrozenPluginContractSignature = new(StringComparer.Ordinal)
    {
        ["DeviceEventPayload"] = ["Int32? ButtonIndex", "Int32? ClickCount", "String SceneId", "String Raw", "String ObjectClass", "String Zone", "Double? Confidence", "String ChimeSound"],
    };

    public static TheoryData<string> PluginContractRecordNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in FrozenPluginContractSignature.Keys.OrderBy(n => n, StringComparer.Ordinal))
        {
            data.Add(name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PluginContractRecordNames))]
    public void The_primary_constructor_of_a_plugin_constructed_contract_never_changes(string recordName)
    {
        var type = typeof(DeviceEventPayload).Assembly.GetTypes().Single(t => t.Name == recordName);

        PrimaryConstructorSignature(type).Should().Equal(FrozenPluginContractSignature[recordName],
            $"a released plugin binds to {recordName}'s exact constructor — parameters may not be added, removed, " +
            "reordered or retyped. A new member goes on an init-only property, which is invisible to a caller.");
    }

    [Fact]
    public void Every_public_canonical_record_is_covered_by_the_frozen_list()
    {
        CanonicalRecords().Select(t => t.Name).Should().BeSubsetOf(FrozenSignature.Keys);
    }

    private static IEnumerable<Type> CanonicalRecords() =>
        typeof(CanonicalDevice).Assembly.GetTypes()
            .Where(t => t.IsPublic && t.Namespace == typeof(CanonicalDevice).Namespace && t.IsClass && !t.IsAbstract)
            .Where(t => t.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is not null);

    private static string[] PrimaryConstructorSignature(Type recordType) =>
        recordType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .First()
            .GetParameters()
            .Select(p => $"{PrettyType(p.ParameterType)} {p.Name}")
            .ToArray();

    private static string PrettyType(Type t)
    {
        if (Nullable.GetUnderlyingType(t) is { } underlying)
        {
            return PrettyType(underlying) + "?";
        }

        if (t.IsGenericType)
        {
            var name = t.Name[..t.Name.IndexOf('`')];
            return $"{name}<{string.Join(",", t.GetGenericArguments().Select(PrettyType))}>";
        }

        return t.Name;
    }
}
