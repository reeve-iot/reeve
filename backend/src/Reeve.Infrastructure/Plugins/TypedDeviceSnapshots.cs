using System.Buffers;
using System.Text.Json;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class TypedDeviceSnapshots
{
    private const string StateKey = "state";
    private const string BatteryLowKey = "batteryLow";
    private const string BatteryLevelKey = "batteryLevel";
    private const string BacklightStateKey = "backlight_mode";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    internal static TypedDeviceSnapshot Build(
        Guid logicalDeviceId,
        string activeExternalId,
        string deviceType,
        DeviceAvailability availability,
        CanonicalDeviceState canonicalState,
        DateTimeOffset now,
        CapabilityAvailabilityDescriptor? descriptor = null)
    {
        using var members = new SnapshotMembers();
        AddCanonicalMembers(members, canonicalState.Device, descriptor);
        members.AddUnmapped(canonicalState.Device.UnmappedProperties);

        return new TypedDeviceSnapshot(
            logicalDeviceId,
            activeExternalId,
            deviceType,
            availability == DeviceAvailability.Online,
            members.Complete(),
            now);
    }

    private static void AddCanonicalMembers(SnapshotMembers members, CanonicalDevice device, CapabilityAvailabilityDescriptor? descriptor)
    {
        switch (device)
        {
            case LightDevice light:
                members.Add("on", light.IsOn);
                members.Add("brightness", light.Brightness);
                members.Add("colorTemp", light.ColorTemperature);
                AddColor(members, light.Color);
                break;
            case SwitchDevice sw:
                AddDeclaredChannels(members, descriptor, "switch.channels", sw.Channels.Select(channel => (channel.Index, channel.IsOn)));
                members.Add(BacklightStateKey, sw.Backlight);
                break;
            case OutletDevice outlet:
                AddDeclaredChannels(members, descriptor, "outlet.channels", outlet.Channels.Select(channel => (channel.Index, channel.IsOn)));
                AddDeclaredMembers(members, descriptor, "outlet.channels",
                    outlet.Channels.Select(channel => (channel.Index, "brightness", (object?)channel.Brightness)));
                AddPower(members, outlet.Power ?? outlet.Channels.Select(c => c.Power).FirstOrDefault(p => p != null));
                break;
            case SensorDevice sensor:
                members.Add("temperature", sensor.Temperature);
                members.Add("humidity", sensor.Humidity);
                members.Add("illuminance", sensor.Illuminance);
                members.Add("pressure", sensor.Pressure);
                members.Add("motion", sensor.MotionDetected);
                members.Add(BatteryLowKey, sensor.BatteryLow);
                members.Add("battery", sensor.BatteryLevel);
                members.Add("contactOpen", sensor.ContactOpen);
                members.Add("co2", sensor.Co2);
                members.Add("voc", sensor.Voc);
                members.Add("pm1", sensor.Pm1);
                members.Add("pm25", sensor.Pm25);
                members.Add("pm10", sensor.Pm10);
                members.Add("formaldehyde", sensor.Formaldehyde);
                members.Add("airQualityIndex", sensor.AirQualityIndex);
                members.Add("soilMoisture", sensor.SoilMoisture);
                members.Add("noise", sensor.Noise);
                members.Add("uvIndex", sensor.UvIndex);
                members.Add("power", sensor.Power);
                members.Add("energy", sensor.Energy);
                members.Add("voltage", sensor.Voltage);
                members.Add("current", sensor.Current);
                members.Add("occupancyDetected", sensor.OccupancyDetected);
                members.Add("presenceDetected", sensor.PresenceDetected);
                members.Add("leakDetected", sensor.LeakDetected);
                members.Add("rainDetected", sensor.RainDetected);
                members.Add("freezeDetected", sensor.FreezeDetected);
                members.Add("vibrationDetected", sensor.VibrationDetected);
                members.Add("tamperDetected", sensor.TamperDetected);
                members.Add("gasDetected", sensor.GasDetected);
                members.Add("energyPrice", sensor.EnergyPrice);
                members.Add("energyPriceCurrency", sensor.EnergyPriceCurrency);
                break;
            case ClimateDevice climate:
                members.Add("currentTemperature", climate.CurrentTemperature);
                members.Add("targetTemperature", climate.TargetTemperature);
                members.Add("mode", climate.Mode);
                members.Add("runningState", climate.RunningState);
                members.Add(BatteryLowKey, climate.BatteryLow);
                members.Add(BatteryLevelKey, climate.BatteryLevel);
                break;
            case ValveDevice valve:
                members.Add("isOpen", valve.IsOpen);
                members.Add(StateKey, valve.State);
                members.Add("position", valve.Position);
                members.Add(BatteryLowKey, valve.BatteryLow);
                break;
            case CoverDevice coverSnap:
                members.Add("position", coverSnap.Position);
                members.Add(StateKey, coverSnap.State);
                members.Add("moving", coverSnap.Moving);
                members.Add("tiltAngle", coverSnap.TiltAngle);
                members.Add("tiltPercent", coverSnap.TiltPercent);
                members.Add("deviceClass", coverSnap.DeviceClass);
                members.Add(BatteryLowKey, coverSnap.BatteryLow);
                break;
            case LockDevice lockSnap:
                members.Add("lockState", lockSnap.LockState);
                members.Add("doorState", lockSnap.DoorState);
                members.Add("changedBy", lockSnap.ChangedBy);
                members.Add(BatteryLevelKey, lockSnap.BatteryLevel);
                members.Add(BatteryLowKey, lockSnap.BatteryLow);
                break;
            case FanDevice fanSnap:
                members.Add("on", fanSnap.IsOn);
                members.Add("fanMode", fanSnap.FanMode);
                members.Add("percent", fanSnap.Percent);
                members.Add("presetMode", fanSnap.PresetMode);
                members.Add("oscillating", fanSnap.Oscillating);
                members.Add("direction", fanSnap.Direction);
                members.Add(BatteryLowKey, fanSnap.BatteryLow);
                break;
            case SmokeCoDetectorDevice detectorSnap:
                members.Add("endOfLife", detectorSnap.EndOfLife);
                members.Add("faultDetected", detectorSnap.FaultDetected);
                members.Add("muted", detectorSnap.Muted);
                members.Add("sensitivity", detectorSnap.Sensitivity);
                members.Add("alarmState", detectorSnap.AlarmState);
                break;
            case GasDetectorDevice gasSnap:
                members.Add("gasDetected", gasSnap.GasDetected);
                members.Add("gasConcentration", gasSnap.GasConcentration);
                members.Add("testMode", gasSnap.TestMode);
                members.Add(BatteryLowKey, gasSnap.BatteryLow);
                members.Add("endOfLife", gasSnap.EndOfLife);
                members.Add("faultDetected", gasSnap.FaultDetected);
                members.Add("muted", gasSnap.Muted);
                members.Add("sensitivity", gasSnap.Sensitivity);
                members.Add("alarmState", gasSnap.AlarmState);
                break;
            case SirenDevice sirenSnap:
                members.Add("on", sirenSnap.IsOn);
                members.Add("tone", sirenSnap.Tone);
                members.Add("volume", sirenSnap.Volume);
                members.Add("duration", sirenSnap.Duration);
                members.Add("strobe", sirenSnap.Strobe);
                break;
            case HumidifierDevice humidifierSnap:
                members.Add("on", humidifierSnap.IsOn);
                members.Add("currentHumidity", humidifierSnap.CurrentHumidity);
                members.Add("targetHumidity", humidifierSnap.TargetHumidity);
                members.Add("mode", humidifierSnap.Mode);
                members.Add("deviceClass", humidifierSnap.DeviceClass);
                members.Add(BatteryLowKey, humidifierSnap.BatteryLow);
                break;
            case WaterHeaterDevice waterHeaterSnap:
                members.Add("on", waterHeaterSnap.IsOn);
                members.Add("currentTemperature", waterHeaterSnap.CurrentTemperature);
                members.Add("targetTemperature", waterHeaterSnap.TargetTemperature);
                members.Add("mode", waterHeaterSnap.Mode);
                members.Add("awayMode", waterHeaterSnap.AwayMode);
                members.Add("boost", waterHeaterSnap.Boost);
                members.Add("boostDuration", waterHeaterSnap.BoostDuration);
                break;
            case VacuumDevice vacuumSnap:
                members.Add("activity", vacuumSnap.Activity);
                members.Add("fanSpeed", vacuumSnap.FanSpeed);
                members.Add(BatteryLevelKey, vacuumSnap.BatteryLevel);
                break;
            case MediaPlayerDevice mediaSnap:
                members.Add("on", mediaSnap.IsOn);
                members.Add(StateKey, mediaSnap.State);
                members.Add("volume", mediaSnap.Volume);
                members.Add("muted", mediaSnap.IsMuted);
                members.Add("source", mediaSnap.Source);
                members.Add("soundMode", mediaSnap.SoundMode);
                members.Add("mediaTitle", mediaSnap.MediaTitle);
                members.Add("mediaArtist", mediaSnap.MediaArtist);
                members.Add("position", mediaSnap.Position);
                members.Add("duration", mediaSnap.Duration);
                break;
            case AlarmControlPanelDevice alarmPanelSnap:
                members.Add(StateKey, alarmPanelSnap.State);
                members.Add(BatteryLowKey, alarmPanelSnap.BatteryLow);
                break;
            case SceneControllerDevice sceneControllerSnap:
                members.Add(BatteryLevelKey, sceneControllerSnap.BatteryLevel);
                members.Add(BatteryLowKey, sceneControllerSnap.BatteryLow);
                members.Add("lastUsedDial", sceneControllerSnap.LastUsedDial);
                break;
            case ChimeDevice chimeSnap:
                members.Add("sound", chimeSnap.Sound);
                members.Add("enabled", chimeSnap.Enabled);
                break;
            case ApplianceDevice applianceSnap:
                members.Add("deviceClass", applianceSnap.DeviceClass);
                members.Add("operationalState", applianceSnap.OperationalState);
                members.Add("mode", applianceSnap.Mode);
                members.Add("phase", applianceSnap.Phase);
                members.Add("remainingTime", applianceSnap.RemainingTime);
                members.Add("error", applianceSnap.Error);
                members.Add("on", applianceSnap.IsOn);
                AddDeclaredMembers(members, descriptor, "appliance.channels", ApplianceChannelMembers(applianceSnap));
                break;
            case AirPurifierDevice airPurifierSnap:
                members.Add("on", airPurifierSnap.IsOn);
                members.Add("fanMode", airPurifierSnap.FanMode);
                members.Add("percent", airPurifierSnap.Percent);
                members.Add("presetMode", airPurifierSnap.PresetMode);
                members.Add("oscillating", airPurifierSnap.Oscillating);
                members.Add("direction", airPurifierSnap.Direction);
                members.Add("temperature", airPurifierSnap.Temperature);
                members.Add("humidity", airPurifierSnap.Humidity);
                members.Add("co2", airPurifierSnap.Co2);
                members.Add("voc", airPurifierSnap.Voc);
                members.Add("pm1", airPurifierSnap.Pm1);
                members.Add("pm25", airPurifierSnap.Pm25);
                members.Add("pm10", airPurifierSnap.Pm10);
                members.Add("formaldehyde", airPurifierSnap.Formaldehyde);
                members.Add("airQualityIndex", airPurifierSnap.AirQualityIndex);
                members.Add("airQuality", airPurifierSnap.AirQuality);
                members.Add("hepaFilterLife", airPurifierSnap.HepaFilterLife);
                members.Add("carbonFilterLife", airPurifierSnap.CarbonFilterLife);
                members.Add("hepaFilterChange", airPurifierSnap.HepaFilterChange);
                members.Add("carbonFilterChange", airPurifierSnap.CarbonFilterChange);
                break;
            case CameraDevice cameraSnap:
                members.Add("streamState", cameraSnap.StreamState);
                members.Add("motion", cameraSnap.Motion);
                members.Add("motionDetection", cameraSnap.MotionDetection);
                members.Add("motionSensitivity", cameraSnap.MotionSensitivity);
                members.Add("privacyShutter", cameraSnap.PrivacyShutter);
                members.Add("livestreamPrivacy", cameraSnap.LivestreamPrivacy);
                members.Add("recordingPrivacy", cameraSnap.RecordingPrivacy);
                members.Add("recording", cameraSnap.Recording);
                members.Add("snapshotRecording", cameraSnap.SnapshotRecording);
                members.Add("nightVision", cameraSnap.NightVision);
                members.Add("nightVisionIllumination", cameraSnap.NightVisionIllumination);
                members.Add("hdrMode", cameraSnap.HdrMode);
                members.Add("imageFlipHorizontal", cameraSnap.ImageFlipHorizontal);
                members.Add("imageFlipVertical", cameraSnap.ImageFlipVertical);
                members.Add("imageRotation", cameraSnap.ImageRotation);
                members.Add("frameRate", cameraSnap.FrameRate);
                members.Add("pan", cameraSnap.Pan);
                members.Add("tilt", cameraSnap.Tilt);
                members.Add("zoom", cameraSnap.Zoom);
                members.Add("ptzPreset", cameraSnap.PtzPreset);
                members.Add("ptzMoving", cameraSnap.PtzMoving);
                members.Add("microphoneMuted", cameraSnap.MicrophoneMuted);
                members.Add("microphoneVolume", cameraSnap.MicrophoneVolume);
                members.Add("microphoneAgc", cameraSnap.MicrophoneAgc);
                members.Add("speakerMuted", cameraSnap.SpeakerMuted);
                members.Add("speakerVolume", cameraSnap.SpeakerVolume);
                members.Add("twoWayTalk", cameraSnap.TwoWayTalk);
                members.Add("statusLight", cameraSnap.StatusLight);
                members.Add("statusLightBrightness", cameraSnap.StatusLightBrightness);
                members.Add("chimeEnabled", cameraSnap.ChimeEnabled);
                members.Add("chimeSound", cameraSnap.ChimeSound);
                members.Add("light", cameraSnap.Light);
                members.Add("lightBrightness", cameraSnap.LightBrightness);
                break;
            case EvChargerDevice evChargerSnap:
                members.Add(StateKey, evChargerSnap.State);
                members.Add("chargingEnabled", evChargerSnap.ChargingEnabled);
                members.Add("maximumChargeCurrent", evChargerSnap.MaximumChargeCurrent);
                members.Add("circuitCapacity", evChargerSnap.CircuitCapacity);
                members.Add("sessionEnergy", evChargerSnap.SessionEnergy);
                members.Add("sessionDuration", evChargerSnap.SessionDuration);
                members.Add("power", evChargerSnap.Power);
                members.Add("energy", evChargerSnap.Energy);
                members.Add("mode", evChargerSnap.Mode);
                members.Add("fault", evChargerSnap.Fault);
                members.Add("stateOfCharge", evChargerSnap.StateOfCharge);
                break;
        }
    }

    private static void AddColor(SnapshotMembers members, ColorValue? color)
    {
        if (color is null) return;
        members.Add("colorR", (int)color.Red);
        members.Add("colorG", (int)color.Green);
        members.Add("colorB", (int)color.Blue);
    }

    private static void AddPower(SnapshotMembers members, PowerSpec? power)
    {
        if (power is null) return;
        members.Add("power", power.Power);
        members.Add("energy", power.Energy);
        members.Add("voltage", power.Voltage);
        members.Add("current", power.Current);
    }

    private static void AddDeclaredChannels(SnapshotMembers members, CapabilityAvailabilityDescriptor? descriptor, string key,
        IEnumerable<(int Index, bool IsOn)> channels)
    {
        foreach (var channel in channels.Where(channel => IsDeclaredChannel(descriptor, key, channel.Index)))
        {
            members.Add(ChannelStateKey(channel.Index), channel.IsOn);
        }
    }

    private static IEnumerable<(int Index, string Member, object? Value)> ApplianceChannelMembers(ApplianceDevice appliance) =>
        (appliance.Channels ?? []).SelectMany(channel => new (int, string, object?)[]
        {
            (channel.Index, "isOn", channel.IsOn),
            (channel.Index, "targetTemperature", channel.TargetTemperature),
            (channel.Index, "currentTemperature", channel.CurrentTemperature),
            (channel.Index, "temperatureLevel", channel.TemperatureLevel),
        });

    private static void AddDeclaredMembers(SnapshotMembers members, CapabilityAvailabilityDescriptor? descriptor, string key,
        IEnumerable<(int Index, string Member, object? Value)> channelMembers)
    {
        var capability = descriptor?.Capabilities.FirstOrDefault(candidate =>
            candidate.Kind == CapabilityKind.Channel && string.Equals(candidate.Key, key, StringComparison.Ordinal));
        if (capability is null) return;
        foreach (var (index, member, value) in channelMembers)
        {
            if (value is not null && ChannelMemberDeclarations.IsDeclared(capability, index, member))
            {
                members.Add(ChannelMemberStateKey(member, index), value);
            }
        }
    }

    private static string ChannelMemberStateKey(string member, int index) => index <= 0 && member != "isOn" ? member : $"{member}_l{index + 1}";

    private static bool IsDeclaredChannel(CapabilityAvailabilityDescriptor? descriptor, string key, int number)
    {
        var capability = descriptor?.Capabilities.FirstOrDefault(candidate =>
            candidate.Kind == CapabilityKind.Channel && string.Equals(candidate.Key, key, StringComparison.Ordinal));
        return capability is not null
            && DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability)?.Contains(number) == true;
    }

    private static string ChannelStateKey(int index) => index <= 0 ? StateKey : $"state_l{index + 1}";

    private sealed class SnapshotMembers : IDisposable
    {
        private readonly ArrayBufferWriter<byte> buffer = new(512);
        private readonly HashSet<string> writtenKeys = new(StringComparer.Ordinal);
        private readonly Utf8JsonWriter writer;

        public SnapshotMembers()
        {
            writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
        }

        public void Add(string key, object? value)
        {
            if (value is null) return;
            writer.WritePropertyName(key);
            JsonSerializer.Serialize(writer, value, SerializerOptions);
            writtenKeys.Add(key);
        }

        public void AddUnmapped(IReadOnlyList<CanonicalUnmappedProperty>? properties)
        {
            foreach (var property in (properties ?? []).Where(property => !writtenKeys.Contains(property.Key)))
            {
                if (TryWriteUnmappedValue(writer, property))
                {
                    writtenKeys.Add(property.Key);
                }
            }
        }

        public Dictionary<string, JsonElement> Complete()
        {
            writer.WriteEndObject();
            writer.Flush();

            var root = JsonElement.Parse(buffer.WrittenSpan, new JsonDocumentOptions { MaxDepth = 65 });
            var properties = new Dictionary<string, JsonElement>(writtenKeys.Count);
            foreach (var property in root.EnumerateObject())
            {
                properties[property.Name] = property.Value;
            }
            return properties;
        }

        public void Dispose() => writer.Dispose();

        private static bool TryWriteUnmappedValue(Utf8JsonWriter writer, CanonicalUnmappedProperty prop)
        {
            var raw = prop.CurrentValue;
            if (raw is null)
            {
                return false;
            }

            switch (prop.ValueType)
            {
                case UnmappedPropertyValueType.Boolean:
                    if (!bool.TryParse(raw, out var b))
                    {
                        return false;
                    }
                    writer.WritePropertyName(prop.Key);
                    JsonSerializer.Serialize(writer, b);
                    return true;
                case UnmappedPropertyValueType.Number:
                    if (!double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var n)
                        || !double.IsFinite(n))
                    {
                        return false;
                    }
                    writer.WritePropertyName(prop.Key);
                    JsonSerializer.Serialize(writer, n);
                    return true;
                case UnmappedPropertyValueType.Json:
                    JsonDocument? doc;
                    try
                    {
                        doc = JsonDocument.Parse(raw);
                    }
                    catch (JsonException)
                    {
                        doc = null;
                    }

                    writer.WritePropertyName(prop.Key);
                    if (doc is null)
                    {
                        JsonSerializer.Serialize(writer, raw);
                    }
                    else
                    {
                        using (doc)
                        {
                            doc.RootElement.WriteTo(writer);
                        }
                    }
                    return true;
                default:
                    writer.WritePropertyName(prop.Key);
                    JsonSerializer.Serialize(writer, raw);
                    return true;
            }
        }
    }
}
