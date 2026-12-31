using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public enum DeviceTileTaxonomy
{
    Control,

    Reading,
}

public enum DeviceTileVisualState
{
    Off,

    OnSettable,

    OnBinary,

    Partial,

    Reading,

    InFlight,

    Failed,

    OfflineStale,

    Unassigned,
}

public sealed partial record DeviceTileState(
    Guid DeviceId,
    string Name,
    DeviceCategory Category,
    string IconKey,
    TileTone Tone,
    DeviceTileTaxonomy Taxonomy,
    DeviceTileVisualState Visual,
    double RuleFill01,
    bool ShowTicks,
    int GangCount,
    bool IsOn,
    string? Hero,
    string StatusLine,
    bool Warn,
    bool IsOffline,
    SoilMoistureLevel? Moisture = null,
    bool CanToggle = false,
    bool ToggleOn = false,
    bool ToggleEnabled = false,
    bool PictureHidden = false,
    string? ChosenLine = null)
{
    public string CompactLine => ChosenLine ?? StatusLine;

    public bool WantsStill => Category == DeviceCategory.Camera && !IsOffline && !PictureHidden;

    private const double MinOnFill = 0.08;

    private const string PercentUnit = "percent";
    private const string ClauseSeparator = " · ";

    private const string ClosedWord = "Closed";
    private const string ClearWord = "Clear";

    private const string NoValue = "—";

    private const string WaterHeaterBoostKey = "waterheater.boost";

    private const string BoostWord = "Boost";

    private const string LastUsedDialKey = "scenecontroller.lastUsedDial";

    private static readonly Dictionary<string, string> EvChargerStateWords = new(StringComparer.Ordinal)
    {
        ["not_plugged_in"] = "Not plugged in",
        ["plugged_in_no_demand"] = "Plugged in",
        ["plugged_in_demand"] = "Ready to charge",
        ["plugged_in_charging"] = "Charging",
        ["plugged_in_discharging"] = "Discharging",
        ["session_ending"] = "Session ending",
        ["fault"] = "Fault",
    };

    private static readonly Dictionary<DeviceCategory, string[]> StateTokenKeys = new()
    {
        [DeviceCategory.Lock] = ["lock.lockState", "lock.doorState"],
        [DeviceCategory.SmokeCoDetector] = ["smokecodetector.alarmState"],
        [DeviceCategory.GasDetector] = ["gasdetector.alarmState"],
        [DeviceCategory.MediaPlayer] = ["mediaplayer.state"],
        [DeviceCategory.AlarmControlPanel] = ["alarmcontrolpanel.state"],
    };

    private static readonly Dictionary<string, (string True, string False)> DetectionWords =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["contactOpen"] = ("Open", ClosedWord),
            ["motionDetected"] = ("Motion", ClearWord),
            ["occupancyDetected"] = ("Occupied", ClearWord),
            ["presenceDetected"] = ("Present", ClearWord),
            ["leakDetected"] = ("Leak", "Dry"),
            ["rainDetected"] = ("Raining", "Dry"),
            ["freezeDetected"] = ("Freezing", ClearWord),
            ["vibrationDetected"] = ("Vibration", "Still"),
            ["tamperDetected"] = ("Tampered", "Intact"),
            ["gasDetected"] = ("Gas", ClearWord),
            ["smokeDetected"] = ("Smoke", ClearWord),
            ["coDetected"] = ("CO", ClearWord),
        };

    public static DeviceTileState From(TypedDeviceSummaryResponse s, DateTimeOffset nowUtc, bool honoursReadingChoice = true)
    {
        var category = DeviceCategories.Of(s.DeviceType);
        var presented = DeviceCategories.Presented(s);
        var on = DeviceOnState.Evaluate(s);
        var taxonomy = on.IsReading ? DeviceTileTaxonomy.Reading : DeviceTileTaxonomy.Control;

        var offline = DeviceReachability.IsUnreachable(s);

        var content = category switch
        {
            DeviceCategory.Climate => ClimateContent(s),
            DeviceCategory.Vacuum => VacuumContent(s),
            DeviceCategory.Camera => CameraContent(s),
            DeviceCategory.Chime => ChimeContent(s),
            DeviceCategory.Appliance => ApplianceContent(s),
            DeviceCategory.AirPurifier => AirPurifierContent(s),
            DeviceCategory.Cover => CoverContent(s),
            DeviceCategory.EvCharger => EvChargerContent(s),
            DeviceCategory.WaterHeater when ReadToggle(s, WaterHeaterBoostKey) == true => new Content(null, BoostWord),
            DeviceCategory.MediaPlayer when !on.IsReading => MediaPlayerContent(s, on),
            _ when on.IsReading => ReadingContent(s, category),
            _ => ControlContent(s, category, on),
        };

        var plan = taxonomy == DeviceTileTaxonomy.Control ? TileToggle.Resolve(s) : null;
        var chosen = honoursReadingChoice ? ChosenReadings(s) : [];
        if (chosen.Count > 0)
        {
            var hasNumberField = plan is null && category != DeviceCategory.Camera;
            content = ChosenContent(s, category, on, chosen, hasNumberField, content.HeatingState);
        }

        var tone = offline ? TileTone.None : TileTones.Resolve(presented, on.IsOn, content.HeatingState);
        var icon = DeviceCategories.IconKey(presented);
        var showTicks = on.IsSettable && taxonomy == DeviceTileTaxonomy.Control;
        var gangCount = on.Gangs >= 2 && taxonomy == DeviceTileTaxonomy.Control ? on.Gangs : 0;
        var (visual, fill) = ResolveVisual(on, taxonomy);

        if (offline)
        {
            return new DeviceTileState(
                s.Id, s.FriendlyName, presented, icon, TileTone.None, taxonomy, DeviceTileVisualState.OfflineStale,
                RuleFill01: 0, showTicks, gangCount, on.IsOn, content.Hero,
                StatusLine: OfflineLine(DeviceReachability.LastObservedAt(s), nowUtc, DeviceReachability.ReportsOffline(s)),
                content.Warn, IsOffline: true, content.Moisture);
        }

        if (taxonomy == DeviceTileTaxonomy.Control && s.RoomId is null)
        {
            visual = DeviceTileVisualState.Unassigned;
        }

        return new DeviceTileState(
            s.Id, s.FriendlyName, presented, icon, tone, taxonomy, visual,
            fill, showTicks, gangCount, on.IsOn, content.Hero, content.State,
            content.Warn, IsOffline: false, content.Moisture,
            CanToggle: plan is not null,
            ToggleOn: plan?.IsOn ?? false,
            ToggleEnabled: plan?.IsReported ?? false,
            PictureHidden: category == DeviceCategory.Camera && CameraPrivacyRule.HidesStill(CameraPrivacyRule.Of(s.CanonicalState)),
            ChosenLine: content.Line);
    }

    public static string OfflineLine(DateTimeOffset? since, DateTimeOffset nowUtc, bool reportsOffline = true)
    {
        var word = reportsOffline ? "Offline" : "Unavailable";
        if (since is not DateTimeOffset at)
        {
            return word;
        }

        return word + ClauseSeparator + Ago(at, nowUtc);
    }

    private static string Ago(DateTimeOffset at, DateTimeOffset nowUtc)
    {
        var age = nowUtc - at;
        return age < TimeSpan.FromMinutes(1) ? "just now"
            : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
            : age < TimeSpan.FromHours(24) ? $"{(int)age.TotalHours} h ago"
            : $"{(int)age.TotalDays} d ago";
    }

    private static (DeviceTileVisualState Visual, double Fill) ResolveVisual(DeviceOnStateInfo on, DeviceTileTaxonomy taxonomy)
    {
        if (taxonomy == DeviceTileTaxonomy.Reading)
        {
            return (DeviceTileVisualState.Reading, 0);
        }

        if (!on.IsOn)
        {
            return (DeviceTileVisualState.Off, 0);
        }

        if (on.IsPartial)
        {
            return (DeviceTileVisualState.Partial, on.Gangs > 0 ? (double)on.GangsOn / on.Gangs : 0);
        }

        return on.IsSettable
            ? (DeviceTileVisualState.OnSettable, Math.Max(on.Level01 ?? 1.0, MinOnFill))
            : (DeviceTileVisualState.OnBinary, 1.0);
    }

    private sealed record Content(
        string? Hero,
        string State,
        bool Warn = false,
        SoilMoistureLevel? Moisture = null,
        string? HeatingState = null,
        string? Line = null);

    private static Content ControlContent(TypedDeviceSummaryResponse s, DeviceCategory category, DeviceOnStateInfo on)
    {
        var state = PowerWord(category, on);
        if (!on.IsOn || on.Gangs >= 2)
        {
            return new Content(null, state);
        }

        if (on.Level01 is double level)
        {
            return new Content(null, state + ClauseSeparator + CanonicalValueFormatter.Number(level * 100.0, PercentUnit));
        }

        if (category == DeviceCategory.Outlet && ReadNumber(s, "outlet.power.power") is double watts)
        {
            return new Content(null, state + ClauseSeparator + CanonicalValueFormatter.Number(watts, "watt"));
        }

        return new Content(null, state);
    }

    private static Content ClimateContent(TypedDeviceSummaryResponse s)
    {
        var current = ReadNumber(s, "climate.currentTemperature");
        var hero = current is double c ? CanonicalValueFormatter.Number(c, "celsius") : null;

        var mode = ReadToken(s, "climate.mode");
        var running = ReadToken(s, "climate.runningState");
        var heatingState = running ?? mode;

        if (ClimateWords.IsOff(mode))
        {
            return new Content(hero, "Off", HeatingState: heatingState);
        }

        var runningLower = running?.ToLowerInvariant();
        var target = ClimateSetpoint(s, runningLower, mode?.ToLowerInvariant());
        var setpoint = target is double t ? CanonicalValueFormatter.Number(t, "celsius") : null;

        string state;
        switch (runningLower)
        {
            case null:
                state = setpoint is not null ? $"Set to {setpoint}"
                    : mode is not null ? CanonicalValueFormatter.Token(mode, NoValue)
                    : NoValue;
                break;
            case "cool" or "heat" or "preheating":
                var action = ClimateWords.Action(runningLower)!;
                state = setpoint is not null ? $"{action} to {setpoint}" : action;
                break;
            default:
                var word = CanonicalValueFormatter.Token(runningLower, NoValue);
                state = setpoint is not null
                    ? $"Set to {setpoint}{ClauseSeparator}{word.ToLowerInvariant()}"
                    : word;
                break;
        }

        return new Content(hero, state, HeatingState: heatingState);
    }

    private static double? ClimateSetpoint(TypedDeviceSummaryResponse s, string? running, string? mode)
    {
        var heating = ReadNumber(s, "climate.heatingSetpoint");
        var cooling = ReadNumber(s, "climate.coolingSetpoint");
        var target = ReadNumber(s, "climate.targetTemperature");
        var lean = running ?? mode;
        return lean switch
        {
            "cool" => cooling ?? target ?? heating,
            "heat" or "preheating" => heating ?? target ?? cooling,
            _ => target ?? heating ?? cooling,
        };
    }

    private static Content VacuumContent(TypedDeviceSummaryResponse s)
    {
        var activity = ReadToken(s, "vacuum.activity");
        var battery = ReadNumber(s, "vacuum.batteryLevel");
        var charge = battery is double b ? CanonicalValueFormatter.Number(b, PercentUnit) : null;

        var state = (activity, charge) switch
        {
            (null, null) => NoValue,
            (null, _) => "Battery " + charge,
            (_, null) => CanonicalValueFormatter.Token(activity, NoValue),
            _ => CanonicalValueFormatter.Token(activity, NoValue) + ClauseSeparator + charge,
        };

        return new Content(null, state);
    }

    private static readonly HashSet<string> BinaryCoverClasses = new(StringComparer.OrdinalIgnoreCase) { "garage", "gate" };

    private static Content CoverContent(TypedDeviceSummaryResponse s)
    {
        var (motion, openness) = CoverStatus(
            ReadNumber(s, "cover.position"), ReadToken(s, "cover.deviceClass"),
            ReadToken(s, "cover.state"), ReadToggle(s, "cover.moving"));
        var state = (motion, openness) switch
        {
            (null, null) => NoValue,
            (null, _) => openness,
            (_, null) => motion,
            _ => motion + ClauseSeparator + openness,
        };
        return new Content(null, state);
    }

    private static (string? Motion, string? Openness) CoverStatus(
        double? position, string? deviceClass, string? state, bool? moving)
    {
        var motion = CoverMotion(state, moving);
        if (position is double p)
        {
            var reported = BinaryCoverClasses.Contains(deviceClass ?? string.Empty) ? (p > 0 ? "Open" : ClosedWord)
                : CanonicalValueFormatter.Number(p, PercentUnit) + " open";
            return (motion, reported);
        }
        var echoed = motion is not null ? null : state switch { "open" => "Open", "close" => ClosedWord, _ => null };
        return (motion, echoed);
    }

    private static string? CoverMotion(string? state, bool? moving)
    {
        if (state == "opening" || (moving == true && state == "open")) return "Opening";
        if (state == "closing" || (moving == true && state == "close")) return "Closing";
        return moving == true ? "Moving" : null;
    }

    private static bool? ReadToggle(TypedDeviceSummaryResponse s, string key) =>
        s.CanonicalState is not null &&
        s.CanonicalState.TryGetValue(key, out var v) &&
        v is { Kind: CapabilityKind.Toggle, Toggle: bool flag }
            ? flag
            : null;

    private static Content ChimeContent(TypedDeviceSummaryResponse s) =>
        new(null, ReadToggle(s, "chime.enabled") == false ? "Disabled" : "Ready");

    private static Content AirPurifierContent(TypedDeviceSummaryResponse s)
    {
        if (ReadToggle(s, "airpurifier.isOn") is not bool isOn)
        {
            return new Content(null, NoValue);
        }

        if (!isOn)
        {
            return new Content(null, CanonicalValueFormatter.ToggleOff);
        }

        return ReadToken(s, "airpurifier.airQuality") is string quality
            ? new Content(null, CanonicalValueFormatter.ToggleOn + ClauseSeparator + CanonicalValueFormatter.Token(quality, NoValue))
            : new Content(null, CanonicalValueFormatter.ToggleOn);
    }

    private static Content ApplianceContent(TypedDeviceSummaryResponse s)
    {
        var operationalState = ReadToken(s, "appliance.operationalState");
        var isOn = ReadToggle(s, "appliance.isOn");
        var word = operationalState is not null ? CanonicalValueFormatter.Token(operationalState, NoValue)
            : isOn is bool on ? (on ? CanonicalValueFormatter.ToggleOn : CanonicalValueFormatter.ToggleOff)
            : NoValue;
        var remaining = ReadNumber(s, "appliance.remainingTime");
        var lead = remaining is double seconds && seconds > 0 && word != NoValue
            ? word + ClauseSeparator + CanonicalValueFormatter.Duration(seconds) + " left"
            : word;
        var channelParts = ApplianceChannelParts(s);
        if (channelParts.Count == 0)
        {
            return new Content(null, lead);
        }

        var parts = new List<string>();
        if (lead != NoValue)
        {
            parts.Add(lead);
        }

        parts.AddRange(channelParts.Take(MaxStateParts - parts.Count));
        return new Content(null, string.Join(ClauseSeparator, parts));
    }

    private const int MaxStateParts = 2;

    private static List<string> ApplianceChannelParts(TypedDeviceSummaryResponse s)
    {
        var entry = s.AvailabilityDescriptor?.Capabilities.FirstOrDefault(c =>
            c.Kind == CapabilityKind.Channel && c.Key == "appliance.channels");
        if (entry is null)
        {
            return [];
        }

        var channels = CanonicalChannels.GetCanonicalChannels(entry, s.CanonicalState);
        var names = ChannelNaming.Resolve(channels.Select(channel => (string?)channel.Label).ToArray());
        var temperatures = new List<string>();
        for (var position = 0; position < channels.Count; position++)
        {
            var channel = channels[position];
            var declared = channel.Members?.Any(m => m.Member == ChannelMemberKeys.CurrentTemperature) == true;
            var key = ChannelMemberKeys.Key(entry.Key, channel.Index, ChannelMemberKeys.CurrentTemperature);
            if (declared && ReadNumber(s, key) is double celsius)
            {
                temperatures.Add(names[position].Text + " " + CanonicalValueFormatter.Number(celsius, "celsius"));
            }
        }

        if (temperatures.Count > 0)
        {
            return temperatures;
        }

        var gangs = channels.Where(channel => channel.DeclaresIsOn).ToArray();
        if (gangs.Length < 2)
        {
            return [];
        }

        var on = gangs.Count(channel => channel.IsOn);
        return [on == gangs.Length ? (gangs.Length == 2 ? "Both on" : "All on") : $"{on} of {gangs.Length} on"];
    }

    private static Content CameraContent(TypedDeviceSummaryResponse s) =>
        new(null, string.Equals(ReadToken(s, "camera.streamState"), "unavailable", StringComparison.OrdinalIgnoreCase)
            ? "Offline"
            : "Live");

    private static Content EvChargerContent(TypedDeviceSummaryResponse s)
    {
        var token = ReadToken(s, "evcharger.state");
        var word = token is null ? null : EvChargerStateWords.GetValueOrDefault(token) ?? CanonicalValueFormatter.Token(token, NoValue);
        var reading = ReadNumber(s, "evcharger.power") is double watts ? CanonicalValueFormatter.Number(watts, "watt")
            : ReadNumber(s, "evcharger.stateOfCharge") is double charge ? CanonicalValueFormatter.Number(charge, PercentUnit)
            : null;
        return (word, reading) switch
        {
            (null, null) => new Content(null, NoValue),
            (null, _) => new Content(null, reading),
            (_, null) => new Content(null, word),
            _ => new Content(null, word + ClauseSeparator + reading),
        };
    }

    private static Content MediaPlayerContent(TypedDeviceSummaryResponse s, DeviceOnStateInfo on)
    {
        if (!on.IsOn)
        {
            return new Content(null, CanonicalValueFormatter.ToggleOff);
        }

        return ReadToken(s, "mediaplayer.state") is string token
            ? new Content(null, CanonicalValueFormatter.Token(token, NoValue))
            : new Content(null, CanonicalValueFormatter.ToggleOn);
    }

    private static Content ReadingContent(TypedDeviceSummaryResponse s, DeviceCategory category)
    {
        var numbers = RankedNumbers(s).Where(c => ReadValue(s, c) is not null).ToList();
        var measures = numbers.Where(c => !IsDiagnostic(c)).ToList();

        var heroCap = measures.FirstOrDefault();
        string? hero = null;
        var warn = false;
        SoilMoistureLevel? moisture = null;
        if (heroCap is not null && ReadValue(s, heroCap) is double reading)
        {
            hero = CanonicalValueFormatter.Number(reading, heroCap.Unit);
            warn = heroCap.Max is double max && reading > max;
            moisture = SoilMoisture.IsSoilMoisture(heroCap.Key) ? SoilMoisture.Classify(reading) : null;
        }

        var state = AlarmLead(s, category, DetectionWords)?.Text
            ?? StateToken(s, category)
            ?? SecondReading(s, measures.Skip(1).FirstOrDefault())
            ?? DetectionWord(s)
            ?? SecondReading(s, numbers.FirstOrDefault(IsDiagnostic))
            ?? (hero is null ? NoValue : string.Empty);

        return new Content(hero, state, warn, moisture);
    }

    private static string? StateToken(TypedDeviceSummaryResponse s, DeviceCategory category)
    {
        if (!StateTokenKeys.TryGetValue(category, out var keys))
        {
            return null;
        }

        foreach (var key in keys)
        {
            if (ReadToken(s, key) is string token)
            {
                return CanonicalValueFormatter.Token(token, NoValue);
            }
        }

        return null;
    }

    private static string? SecondReading(TypedDeviceSummaryResponse s, CapabilityAvailability? cap)
    {
        if (cap is null || ReadValue(s, cap) is not double value)
        {
            return null;
        }

        return ReadingLabel(cap) + " " + CanonicalValueFormatter.Number(value, cap.Unit);
    }

    [System.Text.RegularExpressions.GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial System.Text.RegularExpressions.Regex WordBoundary { get; }

    private static string ReadingLabel(CapabilityAvailability cap)
    {
        if (IsBattery(cap))
        {
            return "Battery";
        }

        if (!string.IsNullOrWhiteSpace(cap.Label))
        {
            return cap.Label.Trim();
        }

        var leaf = cap.Key[(cap.Key.LastIndexOf('.') + 1)..];
        var words = WordBoundary.Replace(leaf, " ").ToLowerInvariant();
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string? DetectionWord(TypedDeviceSummaryResponse s)
    {
        var capabilities = s.AvailabilityDescriptor?.Capabilities;
        if (capabilities is null || s.CanonicalState is null)
        {
            return null;
        }

        foreach (var cap in capabilities.Where(c => c.Kind == CapabilityKind.Toggle))
        {
            var leaf = cap.Key[(cap.Key.LastIndexOf('.') + 1)..];
            if (DetectionWords.TryGetValue(leaf, out var words)
                && s.CanonicalState.TryGetValue(cap.Key, out var value)
                && value is { Kind: CapabilityKind.Toggle, Toggle: bool flag })
            {
                return flag ? words.True : words.False;
            }
        }

        return null;
    }

    private static List<CapabilityAvailability> RankedNumbers(TypedDeviceSummaryResponse s)
    {
        var numbers = s.AvailabilityDescriptor?.Capabilities
            .Where(c => c.Kind == CapabilityKind.Number && c.Key != LastUsedDialKey);
        return numbers is null ? [] : SensorReadingPriority.Order(numbers).ToList();
    }

    private static bool IsBattery(CapabilityAvailability cap) =>
        cap.Key.EndsWith(".battery", StringComparison.OrdinalIgnoreCase)
        || cap.Key.EndsWith(".batteryLevel", StringComparison.OrdinalIgnoreCase)
        || (cap.Label?.Contains("batt", StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool IsDiagnostic(CapabilityAvailability cap) =>
        IsBattery(cap) || SensorReadingPriority.RankOf(cap.Key) >= 900;

    private static double? ReadValue(TypedDeviceSummaryResponse s, CapabilityAvailability cap) =>
        ReadNumber(s, cap.Key);

    private static double? ReadNumber(TypedDeviceSummaryResponse s, string key) =>
        s.CanonicalState is not null &&
        s.CanonicalState.TryGetValue(key, out var v) &&
        v is { Kind: CapabilityKind.Number, Number: double number }
            ? number
            : null;

    private static string? ReadToken(TypedDeviceSummaryResponse s, string key) =>
        s.CanonicalState is not null &&
        s.CanonicalState.TryGetValue(key, out var v) &&
        v is { Kind: CapabilityKind.Enum or CapabilityKind.OpenEnum, Text: { Length: > 0 } text }
            ? text
            : null;
}
