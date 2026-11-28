using System.Collections.Generic;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Canonical tokens for a <see cref="LockDevice"/>'s lock state (<c>lock.lockState</c>). <c>locking</c>/
/// <c>unlocking</c> are reported-only transitional states; <c>unlatched</c> is commandable (HA's unlatch action).</summary>
public static class LockStateTokens
{
    /// <summary>The lock is engaged.</summary>
    public const string Locked = "locked";

    /// <summary>The lock is disengaged.</summary>
    public const string Unlocked = "unlocked";

    /// <summary>The lock mechanism is obstructed and could not complete its last operation.</summary>
    public const string Jammed = "jammed";

    /// <summary>The lock state is not currently known.</summary>
    public const string Unknown = "unknown";

    /// <summary>Transitional: the lock is in the process of engaging (reported-only, not commandable).</summary>
    public const string Locking = "locking";

    /// <summary>Transitional: the lock is in the process of disengaging (reported-only, not commandable).</summary>
    public const string Unlocking = "unlocking";

    /// <summary>The latch is momentarily released (unlatch/open action). Commandable — corresponds to
    /// HA's lock <c>open</c> service and Z2M's <c>OPEN</c> wire command.</summary>
    public const string Unlatched = "unlatched";

    /// <summary>All canonical tokens for <c>lock.lockState</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Locked, Unlocked, Jammed, Unknown, Locking, Unlocking, Unlatched };
}

/// <summary>Canonical tokens for a <see cref="LockDevice"/>'s door state (<c>lock.doorState</c>) — the door
/// panel's open/closed state, a distinct read-only sensor from the lock mechanism.</summary>
public static class DoorStateTokens
{
    /// <summary>The door is fully open.</summary>
    public const string Open = "open";

    /// <summary>The door is fully closed.</summary>
    public const string Closed = "closed";

    /// <summary>The door is in motion, opening.</summary>
    public const string Opening = "opening";

    /// <summary>The door is in motion, closing.</summary>
    public const string Closing = "closing";

    /// <summary>The door is ajar (partially open, not latched).</summary>
    public const string Ajar = "ajar";

    /// <summary>All canonical tokens for <c>lock.doorState</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Open, Closed, Opening, Closing, Ajar };
}

/// <summary>Canonical tokens for a <see cref="CoverDevice"/>'s commanded/reported motion state (<c>cover.state</c>).
/// <c>open</c>/<c>close</c>/<c>stop</c> are commandable; <c>opening</c>/<c>closing</c> are reported-only transitional states.</summary>
public static class CoverStateTokens
{
    /// <summary>The cover is opening / commanded open.</summary>
    public const string Open = "open";

    /// <summary>The cover is closing / commanded closed.</summary>
    public const string Close = "close";

    /// <summary>The cover is/should be held at its current position.</summary>
    public const string Stop = "stop";

    /// <summary>The cover is currently moving in the opening direction (transitional, reported-only).</summary>
    public const string Opening = "opening";

    /// <summary>The cover is currently moving in the closing direction (transitional, reported-only).</summary>
    public const string Closing = "closing";

    /// <summary>All canonical tokens for <c>cover.state</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Open, Close, Stop, Opening, Closing };
}

/// <summary>Canonical tokens for a <see cref="CoverDevice"/>'s device class (<c>cover.deviceClass</c>) — read-only
/// discovery metadata; null means the device exposed no class hint.</summary>
public static class CoverDeviceClassTokens
{
    /// <summary>A motorised garage door.</summary>
    public const string Garage = "garage";

    /// <summary>A horizontal or vertical venetian/roller blind.</summary>
    public const string Blind = "blind";

    /// <summary>A sliding curtain / drape.</summary>
    public const string Curtain = "curtain";

    /// <summary>A roller shade (no slats — position only, no tilt).</summary>
    public const string Shade = "shade";

    /// <summary>All canonical tokens for <c>cover.deviceClass</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Garage, Blind, Curtain, Shade };
}

/// <summary>Canonical tokens for a <see cref="SwitchDevice"/>'s power-on behaviour (<c>switch.powerOnBehavior</c>):
/// the state a switch assumes after a power cut.</summary>
public static class PowerOnBehaviorTokens
{
    /// <summary>Switch stays de-energised after power is restored.</summary>
    public const string StayOff = "stay_off";

    /// <summary>Switch energises after power is restored.</summary>
    public const string TurnOn = "turn_on";

    /// <summary>Switch restores the state it held before the power cut.</summary>
    public const string Previous = "previous";

    /// <summary>All canonical tokens for <c>switch.powerOnBehavior</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { StayOff, TurnOn, Previous };
}

/// <summary>Canonical tokens for a <see cref="ClimateDevice"/>'s system mode (<c>climate.mode</c>).</summary>
public static class ClimateModeTokens
{
    /// <summary>Climate control is disabled (system off).</summary>
    public const string SystemOff = "system_off";

    /// <summary>Actively heating to setpoint.</summary>
    public const string Heat = "heat";

    /// <summary>Actively cooling to setpoint.</summary>
    public const string Cool = "cool";

    /// <summary>Automatically heats or cools to maintain setpoint.</summary>
    public const string Auto = "auto";

    /// <summary>Dehumidify mode.</summary>
    public const string Dry = "dry";

    /// <summary>Circulation only (fan, no heating/cooling).</summary>
    public const string FanOnly = "fan_only";

    /// <summary>All canonical tokens for <c>climate.mode</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { SystemOff, Heat, Cool, Auto, Dry, FanOnly };
}

/// <summary>Canonical tokens for a <see cref="ClimateDevice"/>'s running (action) state (<c>climate.runningState</c>)
/// — what the unit is doing right now.</summary>
public static class ClimateRunningStateTokens
{
    /// <summary>Not actively heating or cooling.</summary>
    public const string Idle = "idle";

    /// <summary>Currently heating.</summary>
    public const string Heat = "heat";

    /// <summary>Currently cooling.</summary>
    public const string Cool = "cool";

    /// <summary>Actively dehumidifying.</summary>
    public const string Drying = "drying";

    /// <summary>Fan-only circulation (no heating/cooling).</summary>
    public const string Fan = "fan";

    /// <summary>Running a defrost cycle.</summary>
    public const string Defrosting = "defrosting";

    /// <summary>Pre-heating before reaching the scheduled setpoint.</summary>
    public const string Preheating = "preheating";

    /// <summary>All canonical tokens for <c>climate.runningState</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Idle, Heat, Cool, Drying, Fan, Defrosting, Preheating };
}

/// <summary>Canonical tokens for a <see cref="ClimateDevice"/>'s preset (<c>climate.preset</c>).</summary>
public static class ClimatePresetTokens
{
    /// <summary>Standard comfort preset.</summary>
    public const string Comfort = "comfort";

    /// <summary>Energy-saving / eco preset.</summary>
    public const string Eco = "eco";

    /// <summary>Away / reduced preset.</summary>
    public const string Away = "away";

    /// <summary>Temporary maximum-output boost preset.</summary>
    public const string Boost = "boost";

    /// <summary>Manual preset (no scheduled program active).</summary>
    public const string Manual = "manual";

    /// <summary>Home (occupied, normal) preset.</summary>
    public const string Home = "home";

    /// <summary>Sleep / night-setback preset.</summary>
    public const string Sleep = "sleep";

    /// <summary>Activity / active-occupancy preset.</summary>
    public const string Activity = "activity";

    /// <summary>All canonical tokens for <c>climate.preset</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Comfort, Eco, Away, Boost, Manual, Home, Sleep, Activity };
}

/// <summary>Canonical tokens for a <see cref="ClimateDevice"/>'s child-lock state (<c>climate.childLock</c>) —
/// reuses lock semantics; the plugin maps the vendor's own lock/unlock (or on/off) tokens to these.</summary>
public static class ChildLockTokens
{
    /// <summary>Child lock engaged (physical controls disabled).</summary>
    public const string Locked = "locked";

    /// <summary>Child lock disengaged.</summary>
    public const string Unlocked = "unlocked";

    /// <summary>All canonical tokens for <c>climate.childLock</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Locked, Unlocked };
}

/// <summary>Canonical tokens for boolean-style climate feature switches expressed as enums (<c>climate.awayMode</c>,
/// <c>climate.autoLock</c>, <c>climate.windowDetection</c>) — the plugin maps the vendor's own on/off tokens to these.</summary>
public static class EnabledDisabledTokens
{
    /// <summary>The feature is enabled / on.</summary>
    public const string Enabled = "enabled";

    /// <summary>The feature is disabled / off.</summary>
    public const string Disabled = "disabled";

    /// <summary>All canonical tokens for the enabled/disabled climate switches.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Enabled, Disabled };
}

/// <summary>Canonical tokens for a <see cref="ClimateDevice"/>'s weekly-schedule program mode (<c>climate.week</c>):
/// how scheduled days are grouped, replacing vendor strings like <c>"5+2"</c>/<c>"6+1"</c>/<c>"7"</c>.</summary>
public static class ScheduleWeekTokens
{
    /// <summary>Five workdays share one program, the two weekend days share another (vendor "5+2").</summary>
    public const string WeekdaysWeekend = "weekdays_weekend";

    /// <summary>Six days share one program, Sunday has its own (vendor "6+1").</summary>
    public const string SixOne = "six_one";

    /// <summary>All seven days share a single program (vendor "7").</summary>
    public const string EveryDay = "every_day";

    /// <summary>Each day has its own independent program.</summary>
    public const string PerDay = "per_day";

    /// <summary>All canonical tokens for <c>climate.week</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { WeekdaysWeekend, SixOne, EveryDay, PerDay };
}

/// <summary>Canonical tokens for a detector device's sensitivity level — shared by
/// <c>smokecodetector.sensitivity</c> and <c>gasdetector.sensitivity</c>.</summary>
public static class DetectorSensitivityTokens
{
    /// <summary>Low sensitivity (fewer alerts, less prone to false positives).</summary>
    public const string Low = "low";

    /// <summary>Standard (default) sensitivity.</summary>
    public const string Standard = "standard";

    /// <summary>High sensitivity (more alerts, earlier warning).</summary>
    public const string High = "high";

    /// <summary>All canonical tokens for detector sensitivity.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Low, Standard, High };
}

/// <summary>Canonical tokens for a detector device's alarm severity state — shared by
/// <c>smokecodetector.alarmState</c> and <c>gasdetector.alarmState</c>.</summary>
public static class AlarmStateTokens
{
    /// <summary>No alarm active; detector is in a normal / standby state.</summary>
    public const string Normal = "normal";

    /// <summary>Low-level or precautionary alarm condition.</summary>
    public const string Warning = "warning";

    /// <summary>High-level / emergency alarm condition.</summary>
    public const string Critical = "critical";

    /// <summary>All canonical tokens for detector alarm state.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Normal, Warning, Critical };
}

/// <summary>Canonical tokens for a <see cref="ClimateDevice"/>'s HVAC fan-speed mode (<c>climate.fanMode</c>) —
/// distinct from <c>fan.fanMode</c> (<see cref="FanDevice"/>); the <c>DeviceType</c> discriminates them.</summary>
public static class ClimateFanModeTokens
{
    /// <summary>Automatic speed selection.</summary>
    public const string Auto = "auto";

    /// <summary>Low speed.</summary>
    public const string Low = "low";

    /// <summary>Medium speed.</summary>
    public const string Medium = "medium";

    /// <summary>High speed.</summary>
    public const string High = "high";

    /// <summary>Maximum (turbo) speed.</summary>
    public const string Turbo = "turbo";

    /// <summary>All canonical tokens for <c>climate.fanMode</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Auto, Low, Medium, High, Turbo };
}

/// <summary>Canonical tokens for a <see cref="ClimateDevice"/>'s vertical swing mode (<c>climate.swingMode</c>)
/// and horizontal swing mode (<c>climate.swingHorizontalMode</c>).</summary>
public static class ClimateSwingModeTokens
{
    /// <summary>Swing disabled (louvre fixed in last position).</summary>
    public const string Off = "off";

    /// <summary>Full sweep swing.</summary>
    public const string On = "on";

    /// <summary>Automatic sweep.</summary>
    public const string Auto = "auto";

    /// <summary>Louvre at low position.</summary>
    public const string Low = "low";

    /// <summary>Louvre at middle position.</summary>
    public const string Mid = "mid";

    /// <summary>Louvre at high position.</summary>
    public const string High = "high";

    /// <summary>Louvre at top position.</summary>
    public const string Top = "top";

    /// <summary>All canonical tokens for <c>climate.swingMode</c> / <c>climate.swingHorizontalMode</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Off, On, Auto, Low, Mid, High, Top };
}

/// <summary>Canonical tokens for a <see cref="FanDevice"/>'s airflow direction (<c>fan.direction</c>).</summary>
public static class FanDirectionTokens
{
    /// <summary>Air is pushed forward (standard operating direction).</summary>
    public const string Forward = "forward";

    /// <summary>Air is reversed (e.g. pulling warm air down from ceiling in winter).</summary>
    public const string Reverse = "reverse";

    /// <summary>All canonical tokens for <c>fan.direction</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Forward, Reverse };
}

/// <summary>Canonical tokens for a <see cref="ValveDevice"/>'s transitional motion state (<c>valve.state</c>) —
/// the static open/closed state is a separate capability, <c>valve.isOpen</c> (Toggle).</summary>
public static class ValveStateTokens
{
    /// <summary>The valve is currently opening.</summary>
    public const string Opening = "opening";

    /// <summary>The valve is currently closing.</summary>
    public const string Closing = "closing";

    /// <summary>The valve has been stopped mid-travel.</summary>
    public const string Stopped = "stopped";

    /// <summary>All canonical tokens for <c>valve.state</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Opening, Closing, Stopped };
}

/// <summary>Canonical tokens for a <see cref="HumidifierDevice"/>'s device class (<c>humidifier.deviceClass</c>) —
/// distinguishes a humidifying device from a dehumidifying one; both share the same capability model.</summary>
public static class HumidifierDeviceClassTokens
{
    /// <summary>Device adds moisture to the air (humidifier).</summary>
    public const string Humidifier = "humidifier";

    /// <summary>Device removes moisture from the air (dehumidifier).</summary>
    public const string Dehumidifier = "dehumidifier";

    /// <summary>All canonical tokens for <c>humidifier.deviceClass</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Humidifier, Dehumidifier };
}

/// <summary>Canonical tokens for a <see cref="VacuumDevice"/>'s current activity/lifecycle state (<c>vacuum.activity</c>)
/// — read-only; the distinct, writable command verbs live in <see cref="VacuumCommandTokens"/>, never these.</summary>
public static class VacuumActivityTokens
{
    /// <summary>The vacuum is actively cleaning.</summary>
    public const string Cleaning = "cleaning";

    /// <summary>The vacuum is parked on its dock / charging base.</summary>
    public const string Docked = "docked";

    /// <summary>The vacuum is idle (stopped mid-floor, neither cleaning nor returning).</summary>
    public const string Idle = "idle";

    /// <summary>The current cleaning cycle is paused.</summary>
    public const string Paused = "paused";

    /// <summary>The vacuum is returning to its dock.</summary>
    public const string Returning = "returning";

    /// <summary>The vacuum is in an error / fault state (stuck, bin full, etc.).</summary>
    public const string Error = "error";

    /// <summary>All canonical tokens for <c>vacuum.activity</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Cleaning, Docked, Idle, Paused, Returning, Error };
}

/// <summary>Canonical tokens for a <see cref="VacuumDevice"/>'s command verbs (<c>vacuum.command</c>) — a closed,
/// writable Enum (not an OpenEnum). <c>locate</c> is write-only/momentary with no read-back, like <see cref="LockStateTokens.Unlatched"/>.</summary>
public static class VacuumCommandTokens
{
    /// <summary>Start (or resume) cleaning.</summary>
    public const string Start = "start";

    /// <summary>Pause the current cleaning cycle.</summary>
    public const string Pause = "pause";

    /// <summary>Stop cleaning (halt in place).</summary>
    public const string Stop = "stop";

    /// <summary>Return to the dock/charging base (<c>return_to_base</c>). Matches the Zigbee2MQTT wire form, so the Z2M translator never special-cases this verb.</summary>
    public const string ReturnToBase = "return_to_base";

    /// <summary>Momentary locate action (the vacuum chirps) — write-only, no read-back state.</summary>
    public const string Locate = "locate";

    /// <summary>All canonical tokens for <c>vacuum.command</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Start, Pause, Stop, ReturnToBase, Locate };
}

/// <summary>Canonical tokens for a <see cref="FanDevice"/>'s fan mode (<c>fan.fanMode</c>).</summary>
public static class FanModeTokens
{
    /// <summary>Fan is stopped.</summary>
    public const string Stopped = "stopped";

    /// <summary>Low speed.</summary>
    public const string Low = "low";

    /// <summary>Medium speed.</summary>
    public const string Medium = "medium";

    /// <summary>High speed.</summary>
    public const string High = "high";

    /// <summary>Automatic speed selection.</summary>
    public const string Auto = "auto";

    /// <summary>All canonical tokens for <c>fan.fanMode</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Stopped, Low, Medium, High, Auto };
}

/// <summary>Canonical tokens for a <see cref="MediaPlayerDevice"/>'s playback state (<c>mediaplayer.state</c>) —
/// reported-only; playback changes via the separate writable <see cref="MediaPlayerCommandTokens"/>. <c>on</c> = powered, state unknown; <c>idle</c> = on, no active media.</summary>
public static class MediaPlayerStateTokens
{
    /// <summary>The player is powered off.</summary>
    public const string Off = "off";

    /// <summary>The player is on but has no active media (no source selected / nothing queued).</summary>
    public const string Idle = "idle";

    /// <summary>Media is currently playing.</summary>
    public const string Playing = "playing";

    /// <summary>Media is loaded but paused.</summary>
    public const string Paused = "paused";

    /// <summary>The player is buffering the stream before playback.</summary>
    public const string Buffering = "buffering";

    /// <summary>The player is in a low-power standby state (powered but idle, awaiting a cast/cue).</summary>
    public const string Standby = "standby";

    /// <summary>The player is powered on but its detailed playback state is not known.</summary>
    public const string On = "on";

    /// <summary>All canonical tokens for <c>mediaplayer.state</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Off, Idle, Playing, Paused, Buffering, Standby, On };
}

/// <summary>Canonical tokens for a <see cref="MediaPlayerDevice"/>'s transport command (<c>mediaplayer.command</c>)
/// — closed and write-only: no persisted "current command" value, the resulting playback state surfaces separately via <see cref="MediaPlayerStateTokens"/>.</summary>
public static class MediaPlayerCommandTokens
{
    /// <summary>Start / resume playback.</summary>
    public const string Play = "play";

    /// <summary>Pause playback (media stays loaded).</summary>
    public const string Pause = "pause";

    /// <summary>Stop playback (media unloaded).</summary>
    public const string Stop = "stop";

    /// <summary>Skip to the next track / item.</summary>
    public const string Next = "next";

    /// <summary>Return to the previous track / item.</summary>
    public const string Previous = "previous";

    /// <summary>All canonical tokens for <c>mediaplayer.command</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Play, Pause, Stop, Next, Previous };
}

/// <summary>Canonical tokens for an <see cref="AlarmControlPanelDevice"/>'s state (<c>alarmcontrolpanel.state</c>) —
/// writing a <see cref="Targets"/> token IS the arm/disarm command; the rest are read-back only. No code/PIN token — that routes through the raw-property escape hatch, never this typed contract.</summary>
public static class AlarmControlPanelStateTokens
{
    /// <summary>The alarm is disarmed (target — user-issuable).</summary>
    public const string Disarmed = "disarmed";

    /// <summary>Armed in "home"/"stay" mode — perimeter armed, interior motion ignored (target — user-issuable).</summary>
    public const string ArmedHome = "armed_home";

    /// <summary>Armed in "away" mode — full protection (target — user-issuable).</summary>
    public const string ArmedAway = "armed_away";

    /// <summary>Armed in "night" mode (target — user-issuable).</summary>
    public const string ArmedNight = "armed_night";

    /// <summary>Armed in "vacation" mode (target — user-issuable).</summary>
    public const string ArmedVacation = "armed_vacation";

    /// <summary>Armed with a custom set of bypassed zones (target — user-issuable).</summary>
    public const string ArmedCustomBypass = "armed_custom_bypass";

    /// <summary>Transitional/read-back: an alarm is pending an entry delay before triggering.</summary>
    public const string Pending = "pending";

    /// <summary>Transitional/read-back: the panel is in its exit delay, arming.</summary>
    public const string Arming = "arming";

    /// <summary>Transitional/read-back: the panel is disarming.</summary>
    public const string Disarming = "disarming";

    /// <summary>Read-back: the alarm has been triggered (sounding).</summary>
    public const string Triggered = "triggered";

    /// <summary>All canonical tokens for <c>alarmcontrolpanel.state</c> (targets first, then transitional/read-back).</summary>
    public static IReadOnlyList<string> All { get; } = new[]
    {
        Disarmed, ArmedHome, ArmedAway, ArmedNight, ArmedVacation, ArmedCustomBypass,
        Pending, Arming, Disarming, Triggered,
    };

    /// <summary>The user-issuable target subset — the only tokens a control may write to arm/disarm; the
    /// plugin's command-side wire map is built from exactly these.</summary>
    public static IReadOnlyList<string> Targets { get; } = new[]
    {
        Disarmed, ArmedHome, ArmedAway, ArmedNight, ArmedVacation, ArmedCustomBypass,
    };
}

/// <summary>Canonical tokens for a <see cref="CameraDevice"/>'s stream state (<c>camera.streamState</c>), read-only.
/// Device <c>Online</c> is a separate axis — a reachable restreamer with a dead camera is online with <c>unavailable</c>.</summary>
public static class CameraStreamStateTokens
{
    /// <summary>The source is reachable; no consumer is attached.</summary>
    public const string Idle = "idle";

    /// <summary>At least one consumer is attached to the stream.</summary>
    public const string Streaming = "streaming";

    /// <summary>The upstream source cannot be reached.</summary>
    public const string Unavailable = "unavailable";

    /// <summary>All canonical tokens for <c>camera.streamState</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Idle, Streaming, Unavailable };
}

/// <summary>Canonical tokens for a three-state automatic setting — the shape Matter calls <c>TriStateAuto</c>
/// (<c>camera.nightVision</c>, <c>camera.nightVisionIllumination</c>).</summary>
public static class TriStateAutoTokens
{
    /// <summary>Forced on.</summary>
    public const string On = "on";

    /// <summary>Forced off.</summary>
    public const string Off = "off";

    /// <summary>The device decides.</summary>
    public const string Auto = "auto";

    /// <summary>All canonical tokens for a tri-state auto capability.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { On, Off, Auto };
}

/// <summary>Canonical tokens for a three-level setting with an automatic mode — Matter's <c>ThreeLevelAuto</c>
/// (<c>camera.statusLightBrightness</c>). Not a percentage: a scalar has no level to carry.</summary>
public static class ThreeLevelAutoTokens
{
    /// <summary>The device decides the level.</summary>
    public const string Auto = "auto";

    /// <summary>The dimmest of the three levels.</summary>
    public const string Low = "low";

    /// <summary>The middle level.</summary>
    public const string Medium = "medium";

    /// <summary>The brightest of the three levels.</summary>
    public const string High = "high";

    /// <summary>All canonical tokens for a three-level auto capability.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Auto, Low, Medium, High };
}

/// <summary>Canonical tokens for a camera's two-way-talk support (<c>camera.twoWayTalk</c>) — read-only capability
/// advertisement mirroring Matter's <c>TwoWayTalkSupportType</c>.</summary>
public static class TwoWayTalkTokens
{
    /// <summary>No two-way audio.</summary>
    public const string None = "none";

    /// <summary>Push-to-talk: one direction at a time.</summary>
    public const string HalfDuplex = "half_duplex";

    /// <summary>Simultaneous both directions.</summary>
    public const string FullDuplex = "full_duplex";

    /// <summary>All canonical tokens for <c>camera.twoWayTalk</c>.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { None, HalfDuplex, FullDuplex };
}

/// <summary>What a vacuum clean mode (<c>vacuum.fanSpeed</c>) DOES, as option semantics. Exactly the standard RVC
/// Clean Mode tags in canonical words, so a non-Matter source can use them and no Matter number reaches core.</summary>
public static class VacuumCleanModeSemanticTokens
{
    /// <summary>The mode vacuums.</summary>
    public const string Vacuum = "vacuum";

    /// <summary>The mode mops.</summary>
    public const string Mop = "mop";

    /// <summary>The mode vacuums first, then mops.</summary>
    public const string VacuumThenMop = "vacuum_then_mop";

    /// <summary>A deep-cleaning mode.</summary>
    public const string DeepClean = "deep_clean";

    /// <summary>The device picks its own settings.</summary>
    public const string Auto = "auto";

    /// <summary>Finishes sooner at some cost to thoroughness.</summary>
    public const string Quick = "quick";

    /// <summary>Quieter operation.</summary>
    public const string Quiet = "quiet";

    /// <summary>Lower noise, typically for when people are nearby.</summary>
    public const string LowNoise = "low_noise";

    /// <summary>Lower energy use.</summary>
    public const string LowEnergy = "low_energy";

    /// <summary>For when the home is empty for a long time.</summary>
    public const string Vacation = "vacation";

    /// <summary>The lowest setting.</summary>
    public const string Min = "min";

    /// <summary>The highest setting.</summary>
    public const string Max = "max";

    /// <summary>For night-time use.</summary>
    public const string Night = "night";

    /// <summary>For day-time use.</summary>
    public const string Day = "day";

    /// <summary>The whole vocabulary, in declaration order.</summary>
    public static IReadOnlyList<string> All { get; } = new[]
    {
        Vacuum, Mop, VacuumThenMop, DeepClean, Auto, Quick, Quiet, LowNoise, LowEnergy, Vacation, Min, Max, Night, Day,
    };
}

/// <summary>Which capability keys accept option semantics, and from which closed vocabulary. The single place the
/// authoring filter and the bridge conformance generator read; a key absent here accepts none.</summary>
public static class CanonicalOptionSemantics
{
    /// <summary>Every declared vocabulary, keyed by capability key.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> All { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["vacuum.fanSpeed"] = VacuumCleanModeSemanticTokens.All,
        };

    /// <summary>The vocabulary declared for <paramref name="capabilityKey"/>, or null when it declares none.</summary>
    public static IReadOnlyList<string>? For(string capabilityKey) =>
        All.TryGetValue(capabilityKey, out var vocabulary) ? vocabulary : null;
}
