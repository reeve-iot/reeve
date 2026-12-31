using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed partial record DeviceTileState
{
    private const string BatteryLowKey = "sensor.batteryLow";

    private const string RemainingTimeKey = "appliance.remainingTime";

    private static readonly HashSet<string> ChoosableToggles = new(StringComparer.Ordinal)
    {
        "sensor.contactOpen", "sensor.motionDetected", "sensor.occupancyDetected", "sensor.presenceDetected",
        "sensor.leakDetected", "sensor.rainDetected", "sensor.freezeDetected", "sensor.vibrationDetected",
        "sensor.tamperDetected", "sensor.gasDetected", BatteryLowKey,
    };

    private sealed record Lead(string Text, params string[] Keys);

    private static readonly Dictionary<string, (string True, string False)> StateToggleWords = new(StringComparer.Ordinal)
    {
        ["isOn"] = (CanonicalValueFormatter.ToggleOn, CanonicalValueFormatter.ToggleOff),
        ["isOpen"] = ("Open", ClosedWord),
        ["contactOpen"] = ("Open", ClosedWord),
        ["motion"] = ("Motion", string.Empty),
        ["motionDetected"] = ("Motion", ClearWord),
        ["occupancyDetected"] = ("Occupied", ClearWord),
        ["presenceDetected"] = ("Present", ClearWord),
        ["leakDetected"] = ("Wet", "Dry"),
        ["rainDetected"] = ("Raining", "Dry"),
        ["freezeDetected"] = ("Freezing", ClearWord),
        ["vibrationDetected"] = ("Vibration", "Still"),
        ["tamperDetected"] = ("Tamper", "OK"),
        ["gasDetected"] = ("Gas", ClearWord),
        ["smokeDetected"] = ("Smoke", ClearWord),
        ["coDetected"] = ("CO", ClearWord),
        ["faultDetected"] = ("Fault", "OK"),
        ["privacyShutter"] = ("Privacy on", string.Empty),
        ["livestreamPrivacy"] = ("Privacy on", string.Empty),
    };

    private static List<CapabilityAvailability> ChosenReadings(TypedDeviceSummaryResponse s)
    {
        var capabilities = s.AvailabilityDescriptor?.Capabilities ?? [];
        return (s.BasicTilePreferences?.StateLine?.CapabilityKeys ?? [])
            .SelectMany(key => capabilities.Where(c => c.Key == key && IsChoosable(c)).Take(1))
            .ToList();
    }

    private static bool IsChoosable(CapabilityAvailability cap) => cap.Kind switch
    {
        CapabilityKind.Enum or CapabilityKind.OpenEnum => true,
        CapabilityKind.Number => cap.Unit is not ("watt_hour" or "kilowatt_hour"),
        CapabilityKind.Toggle => ChoosableToggles.Contains(cap.Key),
        _ => false,
    };

    private static Content ChosenContent(
        TypedDeviceSummaryResponse s,
        DeviceCategory category,
        DeviceOnStateInfo on,
        List<CapabilityAvailability> chosen,
        bool hasNumberField,
        string? heatingState)
    {
        var lead = LeadWord(s, category, on);
        var spoken = chosen
            .Where(cap => lead?.Keys.Contains(cap.Key) != true)
            .Select(cap => (Cap: cap, Text: Speak(s, cap)))
            .Where(reading => reading.Text is not null && !string.Equals(reading.Text, lead?.Text, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var big = hasNumberField
            ? spoken.Select(reading => reading.Cap).FirstOrDefault(cap => cap.Kind == CapabilityKind.Number)
            : null;

        string? hero = null;
        var warn = false;
        SoilMoistureLevel? moisture = null;
        if (big is not null && ReadValue(s, big) is double value)
        {
            hero = Measure(big, value);
            warn = big.Max is double max && value > max;
            moisture = SoilMoisture.IsSoilMoisture(big.Key) ? SoilMoisture.Classify(value) : null;
        }

        string Join(IEnumerable<string?> parts) =>
            string.Join(ClauseSeparator, parts.Prepend(lead?.Text).Where(part => !string.IsNullOrEmpty(part)));

        var state = Join(spoken.Where(reading => reading.Cap != big).Select(reading => reading.Text));
        var line = Join(spoken.Select(reading => reading.Text));
        return new Content(
            hero,
            state.Length == 0 && hero is null ? NoValue : state,
            warn,
            moisture,
            heatingState,
            line.Length == 0 ? NoValue : line);
    }

    private static string Measure(CapabilityAvailability cap, double value) =>
        cap.Key == RemainingTimeKey
            ? CanonicalValueFormatter.Duration(value)
            : CanonicalValueFormatter.Number(value, cap.Unit);

    private static string? Speak(TypedDeviceSummaryResponse s, CapabilityAvailability cap) => cap.Kind switch
    {
        CapabilityKind.Number => SpeakNumber(s, cap),
        CapabilityKind.Toggle => ReadToggle(s, cap.Key) is bool flag ? ToggleWords(cap.Key, flag) : null,
        _ => ReadToken(s, cap.Key) is string token ? TokenWord(cap.Key, token) : null,
    };

    private static string? SpeakNumber(TypedDeviceSummaryResponse s, CapabilityAvailability cap)
    {
        if (ReadValue(s, cap) is not double value)
        {
            return null;
        }

        if (cap.Key == RemainingTimeKey)
        {
            return value > 0 ? Measure(cap, value) + " left" : null;
        }

        return ReadingLabel(cap) + " " + Measure(cap, value);
    }

    private static string ToggleWords(string key, bool flag)
    {
        if (key == BatteryLowKey)
        {
            return flag ? "Battery low" : "Battery OK";
        }

        var words = StateToggleWords[Leaf(key)];
        return flag ? words.True : words.False;
    }

    private static string Leaf(string key) => key[(key.LastIndexOf('.') + 1)..];

    private static Lead? StateToggleLead(TypedDeviceSummaryResponse s)
    {
        foreach (var cap in s.AvailabilityDescriptor?.Capabilities.Where(c => c.Kind == CapabilityKind.Toggle) ?? [])
        {
            var name = Leaf(cap.Key);
            if (!StateToggleWords.ContainsKey(name) && !name.EndsWith("Detected", StringComparison.Ordinal))
            {
                continue;
            }

            if (ReadToggle(s, cap.Key) is not bool flag)
            {
                continue;
            }

            var words = StateToggleWords.TryGetValue(name, out var known) ? known : (True: "Detected", False: ClearWord);
            var text = flag ? words.True : words.False;
            if (text.Length > 0)
            {
                return new Lead(text, cap.Key);
            }
        }

        return null;
    }

    private static string TokenWord(string key, string token) =>
        key == "evcharger.state" && EvChargerStateWords.TryGetValue(token, out var word)
            ? word
            : CanonicalValueFormatter.Token(token, NoValue);

    private static Lead? TokenLead(TypedDeviceSummaryResponse s, params string[] keys) =>
        keys.Where(key => ReadToken(s, key) is not null)
            .Select(key => new Lead(TokenWord(key, ReadToken(s, key)!), key))
            .FirstOrDefault();

    private static Lead? ToggleLead(TypedDeviceSummaryResponse s, string key, string on, string off) =>
        ReadToggle(s, key) is bool flag ? new Lead(flag ? on : off, key) : null;

    private static Lead? LeadWord(TypedDeviceSummaryResponse s, DeviceCategory category, DeviceOnStateInfo on) =>
        category switch
        {
            DeviceCategory.Climate => ClimateWords.IsOff(ReadToken(s, "climate.mode"))
                ? new Lead(CanonicalValueFormatter.ToggleOff, "climate.mode")
                : TokenLead(s, "climate.runningState", "climate.mode"),
            DeviceCategory.Cover => CoverLead(s),
            DeviceCategory.Camera => new Lead(CameraContent(s).State),
            DeviceCategory.Chime => new Lead(ChimeContent(s).State),
            DeviceCategory.Vacuum => TokenLead(s, "vacuum.activity"),
            DeviceCategory.Appliance => TokenLead(s, "appliance.operationalState")
                ?? ToggleLead(s, "appliance.isOn", CanonicalValueFormatter.ToggleOn, CanonicalValueFormatter.ToggleOff),
            DeviceCategory.EvCharger => TokenLead(s, "evcharger.state"),
            DeviceCategory.AirPurifier => ToggleLead(s, "airpurifier.isOn", CanonicalValueFormatter.ToggleOn, CanonicalValueFormatter.ToggleOff),
            DeviceCategory.WaterHeater when ReadToggle(s, WaterHeaterBoostKey) == true => new Lead(BoostWord, WaterHeaterBoostKey),
            DeviceCategory.MediaPlayer => ReadToggle(s, "mediaplayer.isOn") == false
                ? new Lead(CanonicalValueFormatter.ToggleOff, "mediaplayer.isOn")
                : TokenLead(s, "mediaplayer.state")
                    ?? ToggleLead(s, "mediaplayer.isOn", CanonicalValueFormatter.ToggleOn, CanonicalValueFormatter.ToggleOff),
            _ when StateTokenKeys.TryGetValue(category, out var keys) => TokenLead(s, keys) ?? StateToggleLead(s),
            _ when !on.IsReading => new Lead(PowerWord(category, on)),
            _ => StateToggleLead(s),
        };

    private static Lead? CoverLead(TypedDeviceSummaryResponse s)
    {
        var text = CoverContent(s).State;
        if (text == NoValue)
        {
            return null;
        }

        var position = ReadNumber(s, "cover.position");
        var (motion, openness) = CoverStatus(
            position, ReadToken(s, "cover.deviceClass"), ReadToken(s, "cover.state"), ReadToggle(s, "cover.moving"));
        var keys = new List<string>();
        if (motion is not null)
        {
            keys.Add("cover.state");
        }

        if (openness is not null)
        {
            keys.Add(position is null ? "cover.state" : "cover.position");
        }

        return new Lead(text, [.. keys]);
    }

    private static string PowerWord(DeviceCategory category, DeviceOnStateInfo on)
    {
        var isValve = category == DeviceCategory.Valve;
        if (!on.IsOn)
        {
            return isValve ? ClosedWord : CanonicalValueFormatter.ToggleOff;
        }

        if (on.Gangs >= 2)
        {
            return on.GangsOn == on.Gangs ? (on.Gangs == 2 ? "Both on" : "All on") : $"{on.GangsOn} of {on.Gangs} on";
        }

        return isValve ? "Open" : CanonicalValueFormatter.ToggleOn;
    }
}
