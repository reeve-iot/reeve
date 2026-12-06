using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public sealed partial class CapabilityGroup : ObservableObject
{
    private const int SummaryParts = 3;

    public CapabilityGroup(string slug, string title, IReadOnlyList<DeviceControlRow> rows, bool isExpanded)
    {
        Slug = slug;
        Title = title;
        Rows = rows;
        IsExpanded = isExpanded;
        HasControls = rows.Any(row => row.IsControllable);

        foreach (var row in Listened())
        {
            row.PropertyChanged += OnRowChanged;
        }

        Summary = BuildSummary();
    }

    public string Slug { get; }

    public string Title { get; }

    public IReadOnlyList<DeviceControlRow> Rows { get; }

    public bool HasControls { get; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    public string AccessibleDescription => $"{Title}, {(IsExpanded ? "expanded" : "collapsed")}. {Summary}";

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(AccessibleDescription));

    [ObservableProperty]
    public partial string Summary { get; set; }

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    public void Detach()
    {
        foreach (var row in Listened())
        {
            row.PropertyChanged -= OnRowChanged;
        }

        foreach (var pad in Rows.OfType<CameraPtzPadRow>())
        {
            pad.Detach();
        }
    }

    private IEnumerable<DeviceControlRow> Listened()
        => Rows
            .Concat(Rows.OfType<ChannelControlRow>().SelectMany(channel => channel.Gangs))
            .Concat(Rows.OfType<CameraPtzPadRow>().SelectMany(pad => new DeviceControlRow?[] { pad.Pan, pad.Tilt }).OfType<DeviceControlRow>());

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e) => Summary = BuildSummary();

    partial void OnSummaryChanged(string value) => OnPropertyChanged(nameof(AccessibleDescription));

    private string BuildSummary()
    {
        var parts = Rows.Select(DescribeRow).ToArray();
        var shown = parts.Take(SummaryParts).ToArray();
        var hidden = parts.Length - shown.Length;
        var text = string.Join(" · ", shown);

        return hidden > 0 ? $"+{hidden} more · {text}" : text;
    }

    private static readonly Dictionary<string, (string True, string False)> ToggleWording = new(StringComparer.OrdinalIgnoreCase)
    {
        ["camera.motion"] = ("Detected", "Clear"),
        ["camera.privacyShutter"] = ("Closed", "Open"),
        ["camera.ptzMoving"] = ("Moving", "Stopped"),
    };

    private static string DescribeRow(DeviceControlRow row) => row switch
    {
        CameraPtzPadRow pad => pad.PositionDisplay,
        ToggleControlRow toggle => $"{toggle.Label} {DescribeToggle(toggle)}",
        NumberControlRow number => $"{number.Label} {number.ValueDisplay}",
        EnumControlRow enumRow => $"{enumRow.Label} {enumRow.SelectedOption?.Display ?? CanonicalValueFormatter.Missing}",
        ReadingControlRow reading => $"{reading.Label} {reading.ValueDisplay}",
        TextControlRow text => $"{text.Label} {(string.IsNullOrWhiteSpace(text.Value) ? CanonicalValueFormatter.Missing : text.Value)}",
        ChannelControlRow channel => $"{channel.Label} {channel.Gangs.Count(gang => gang.IsOn)}/{channel.Gangs.Count} on",
        ColorControlRow color => $"{color.Label} {(string.IsNullOrWhiteSpace(color.Hex) ? CanonicalValueFormatter.Missing : color.Hex)}",
        _ => row.Label,
    };

    private static string DescribeToggle(ToggleControlRow toggle)
    {
        if (!toggle.HasReport)
        {
            return CanonicalValueFormatter.Missing;
        }

        return ToggleWording.TryGetValue(toggle.Key, out var wording)
            ? (toggle.IsOn ? wording.True : wording.False)
            : (toggle.IsOn ? "On" : "Off");
    }
}

public static class CameraCapabilityGroups
{
    public const string StreamStateKey = "camera.streamState";

    public const string PanKey = "camera.pan";

    public const string TiltKey = "camera.tilt";

    public const string MovingKey = "camera.ptzMoving";

    public const string PtzSlug = "ptz";

    private static readonly (string Slug, string Title, string[] Keys)[] Definitions =
    [
        ("stream", "Stream", [StreamStateKey]),
        (PtzSlug, "Pan, tilt & zoom", [PanKey, TiltKey, "camera.zoom", "camera.ptzPreset", MovingKey]),
        ("privacy", "Privacy", ["camera.livestreamPrivacy", "camera.recordingPrivacy", "camera.privacyShutter"]),
        ("recording", "Recording", ["camera.recording", "camera.snapshotRecording"]),
        ("audio", "Audio", ["camera.microphoneMuted", "camera.microphoneVolume", "camera.speakerMuted", "camera.speakerVolume", "camera.microphoneAgc", "camera.twoWayTalk"]),
        ("detection", "Detection", ["camera.motion", "camera.motionDetection", "camera.motionSensitivity"]),
        ("image", "Image", ["camera.nightVision", "camera.nightVisionIllumination", "camera.hdrMode", "camera.imageFlipHorizontal", "camera.imageFlipVertical", "camera.imageRotation", "camera.frameRate"]),
        ("indicators", "Indicators", ["camera.statusLight", "camera.statusLightBrightness"]),
        ("chime", "Chime", ["camera.chimeEnabled", "camera.chimeSound"]),
    ];

    public sealed record Result(DeviceControlRow? StreamState, IReadOnlyList<CapabilityGroup> Groups);

    public static Result Build(
        IEnumerable<DeviceControlRow> rows,
        bool canControl = true,
        Func<IReadOnlyList<DeviceCommandValue>, Task>? sendBatch = null,
        TimeProvider? timeProvider = null,
        Action<Action>? dispatch = null,
        ViewMode viewMode = ViewMode.Advanced)
    {
        var basic = viewMode == ViewMode.Basic;
        var all = rows.ToList();
        var streamState = all.FirstOrDefault(row =>
            string.Equals(row.Key, StreamStateKey, StringComparison.OrdinalIgnoreCase) && row is ReadingControlRow);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (streamState is not null)
        {
            claimed.Add(streamState.Key);
        }

        var groups = new List<CapabilityGroup>();

        var pad = BuildPad(all, canControl, sendBatch, timeProvider, dispatch, showSliders: !basic);

        foreach (var (slug, title, keys) in Definitions)
        {
            var members = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
            var band = all.Where(row => members.Contains(row.Key) && row != streamState).ToArray();
            var shown = basic ? band.Where(row => !IsMoving(row) && !IsAxis(row)).ToArray() : band;
            if (band.Length == 0)
            {
                continue;
            }

            foreach (var row in band)
            {
                claimed.Add(row.Key);
            }

            if (pad is not null && string.Equals(slug, PtzSlug, StringComparison.Ordinal))
            {
                claimed.Add(pad.Key);
                shown =
                [
                    pad,
                    .. shown.Where(row => !ReferenceEquals(row, pad.Pan) && !ReferenceEquals(row, pad.Tilt)),
                ];
            }

            if (shown.Length > 0)
            {
                groups.Add(new CapabilityGroup(slug, title, shown, isExpanded: false));
            }
        }

        var leftovers = all.Where(row => !claimed.Contains(row.Key)).ToArray();
        if (leftovers.Length > 0)
        {
            groups.Add(new CapabilityGroup("other", "Other", leftovers, isExpanded: false));
        }

        var opener = groups.FirstOrDefault(group => group.HasControls) ?? groups.FirstOrDefault();
        if (opener is not null)
        {
            opener.IsExpanded = true;
        }

        return new Result(streamState, groups);
    }

    private static CameraPtzPadRow? BuildPad(
        IReadOnlyList<DeviceControlRow> all,
        bool canControl,
        Func<IReadOnlyList<DeviceCommandValue>, Task>? sendBatch,
        TimeProvider? timeProvider,
        Action<Action>? dispatch,
        bool showSliders)
    {
        if (sendBatch is null)
        {
            return null;
        }

        var pan = Axis(all, PanKey);
        var tilt = Axis(all, TiltKey);
        if (pan is null && tilt is null)
        {
            return null;
        }

        var moving = all.FirstOrDefault(row => string.Equals(row.Key, MovingKey, StringComparison.OrdinalIgnoreCase));
        return new CameraPtzPadRow(pan, tilt, moving, canControl, sendBatch, timeProvider, dispatch, showSliders);
    }

    private static bool IsAxis(DeviceControlRow row)
        => string.Equals(row.Key, PanKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(row.Key, TiltKey, StringComparison.OrdinalIgnoreCase);

    private static bool IsMoving(DeviceControlRow row)
        => string.Equals(row.Key, MovingKey, StringComparison.OrdinalIgnoreCase);

    private static NumberControlRow? Axis(IReadOnlyList<DeviceControlRow> all, string key)
        => all.OfType<NumberControlRow>().FirstOrDefault(row => string.Equals(row.Key, key, StringComparison.OrdinalIgnoreCase));
}
