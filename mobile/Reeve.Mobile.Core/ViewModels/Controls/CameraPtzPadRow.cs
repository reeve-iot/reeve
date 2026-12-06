using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class PtzAxis
{
    public const double FallbackNudgeDegrees = 5d;

    public const int NudgesPerRange = 20;

    public static bool IsBounded(NumberControlRow axis) => axis.HasDeclaredRange && axis.Maximum > axis.Minimum;

    public static double NudgeStep(NumberControlRow axis)
    {
        if (axis.Step is double declared && declared > 0)
        {
            return declared;
        }

        return IsBounded(axis) ? (axis.Maximum - axis.Minimum) / NudgesPerRange : FallbackNudgeDegrees;
    }

    public static double Clamp(double value, NumberControlRow axis)
    {
        var bounded = IsBounded(axis);
        var step = axis.Step is double declared && declared > 0 ? declared : (double?)null;
        var origin = bounded ? axis.Minimum : 0d;
        var snapped = step is null ? value : origin + Math.Round((value - origin) / step.Value) * step.Value;

        var next = Math.Round(snapped, 6, MidpointRounding.AwayFromZero);

        if (!bounded)
        {
            return next;
        }

        return Math.Clamp(next, axis.Minimum, axis.Maximum);
    }

    public static double RestPosition(NumberControlRow axis)
    {
        var neutral = axis.Minimum <= 0 && axis.Maximum >= 0 ? 0d : (axis.Minimum + axis.Maximum) / 2d;
        return Clamp(neutral, axis);
    }
}

public sealed partial class CameraPtzPadRow : DeviceControlRow
{
    public const string PadKey = "camera.ptzPad";

    public static readonly TimeSpan CommitDebounce = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan SettleCap = TimeSpan.FromMinutes(5);

    private readonly Func<IReadOnlyList<DeviceCommandValue>, Task>? send;
    private readonly TimeProvider timeProvider;
    private readonly Action<Action> dispatch;
    private readonly object gate = new();

    private double? pendingPan;
    private double? pendingTilt;

    private ITimer? commitTimer;
    private ITimer? settleTimer;
    private ITimer? capTimer;

    public CameraPtzPadRow(
        NumberControlRow? pan,
        NumberControlRow? tilt,
        DeviceControlRow? moving,
        bool isControllable,
        Func<IReadOnlyList<DeviceCommandValue>, Task>? send,
        TimeProvider? timeProvider = null,
        Action<Action>? dispatch = null,
        bool showSliders = true)
        : base(PadKey, "Aim", CapabilityKind.Number, isControllable)
    {
        ShowSliders = showSliders;
        Pan = pan;
        Tilt = tilt;
        Moving = moving;
        this.send = send;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.dispatch = dispatch ?? (action => action());

        if (moving is not null)
        {
            moving.PropertyChanged += OnMovingChanged;
        }
    }

    public NumberControlRow? Pan { get; }

    public NumberControlRow? Tilt { get; }

    public DeviceControlRow? Moving { get; }

    public bool ShowSliders { get; }

    public bool HasPan => Pan is not null;

    public bool HasTilt => Tilt is not null;

    public bool CanPan => IsControllable && Pan is { IsControllable: true, IsCritical: false };

    public bool CanTilt => IsControllable && Tilt is { IsControllable: true, IsCritical: false };

    public bool IsMoving => Moving switch
    {
        ToggleControlRow toggle => toggle is { HasReport: true, IsOn: true },
        ReadingControlRow reading => string.Equals(reading.ValueDisplay, CanonicalValueFormatter.ToggleOn, StringComparison.Ordinal),
        _ => false,
    };

    public bool HasHome => Pan is not null && Tilt is not null && PtzAxis.IsBounded(Pan) && PtzAxis.IsBounded(Tilt);

    public bool ShowHome => HasHome && !IsMoving;

    public string PositionDisplay
    {
        get
        {
            var parts = new[] { Pan, Tilt }
                .Where(axis => axis is not null)
                .Select(axis => $"{axis!.Label} {axis.ValueDisplay}")
                .ToArray();
            return parts.Length == 0 ? CanonicalValueFormatter.Missing : string.Join(", ", parts);
        }
    }

    [RelayCommand]
    private void PanLeft() => Nudge(Pan, CanPan, -1);

    [RelayCommand]
    private void PanRight() => Nudge(Pan, CanPan, +1);

    [RelayCommand]
    private void TiltUp() => Nudge(Tilt, CanTilt, +1);

    [RelayCommand]
    private void TiltDown() => Nudge(Tilt, CanTilt, -1);

    [RelayCommand]
    private void Centre()
    {
        if (!HasHome || !CanPan || !CanTilt || Pan is null || Tilt is null)
        {
            return;
        }

        Queue(Pan, PtzAxis.RestPosition(Pan), isPan: true);
        Queue(Tilt, PtzAxis.RestPosition(Tilt), isPan: false);
        ArmCommit();
    }

    [RelayCommand]
    private void CommitPanDrag() => CommitDrag(Pan, CanPan, isPan: true);

    [RelayCommand]
    private void CommitTiltDrag() => CommitDrag(Tilt, CanTilt, isPan: false);

    private void CommitDrag(NumberControlRow? axis, bool allowed, bool isPan)
    {
        if (axis is null || !allowed)
        {
            return;
        }

        Queue(axis, PtzAxis.Clamp(axis.Value, axis), isPan);
        ArmCommit();
    }

    private void Nudge(NumberControlRow? axis, bool allowed, int direction)
    {
        if (axis is null || !allowed || BlockedReason(axis, allowed, direction) is not null)
        {
            return;
        }

        var current = CurrentOf(axis);
        if (current is not double from)
        {
            return;
        }

        Queue(axis, PtzAxis.Clamp(from + (direction * PtzAxis.NudgeStep(axis)), axis), ReferenceEquals(axis, Pan));
        ArmCommit();
    }

    public string? BlockedReason(NumberControlRow? axis, bool allowed, int direction)
    {
        if (axis is null)
        {
            return null;
        }

        if (!allowed)
        {
            return axis.IsCritical && IsControllable && axis.IsControllable
                ? "Marked critical"
                : "You cannot control this camera";
        }

        if (CurrentOf(axis) is not double current)
        {
            return "Waiting for the camera to report its position";
        }

        return PtzAxis.Clamp(current + (direction * PtzAxis.NudgeStep(axis)), axis) == current
            ? "Already at the limit"
            : null;
    }

    private static double? CurrentOf(NumberControlRow axis) => axis.HasReport ? axis.Value : null;

    private void Queue(NumberControlRow axis, double target, bool isPan)
    {
        lock (gate)
        {
            if (isPan)
            {
                pendingPan = target;
            }
            else
            {
                pendingTilt = target;
            }
        }

        axis.Hold = true;
        axis.Value = target;
        OnPropertyChanged(nameof(PositionDisplay));
    }

    private void ArmCommit()
    {
        lock (gate)
        {
            commitTimer?.Dispose();
            commitTimer = timeProvider.CreateTimer(_ => dispatch(Flush), null, CommitDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    public void Flush()
    {
        List<DeviceCommandValue> values = [];

        lock (gate)
        {
            commitTimer?.Dispose();
            commitTimer = null;

            if (pendingPan is double pan && Pan is not null)
            {
                values.Add(DeviceCommandValue.Number(Pan.Key, pan));
            }

            if (pendingTilt is double tilt && Tilt is not null)
            {
                values.Add(DeviceCommandValue.Number(Tilt.Key, tilt));
            }

            pendingPan = null;
            pendingTilt = null;
        }

        if (values.Count == 0)
        {
            return;
        }

        ArmHold();

        if (send is null)
        {
            return;
        }

        _ = SendAsync(values);
    }

    private async Task SendAsync(IReadOnlyList<DeviceCommandValue> values)
    {
        try
        {
            await send!(values).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ptz] commit failed: {ex.Message}");
        }
    }

    private void ArmHold()
    {
        lock (gate)
        {
            capTimer?.Dispose();
            capTimer = timeProvider.CreateTimer(_ => dispatch(Release), null, SettleCap, Timeout.InfiniteTimeSpan);
        }

        ArmGrace();
    }

    private void ArmGrace()
    {
        lock (gate)
        {
            settleTimer?.Dispose();
            settleTimer = IsMoving
                ? null
                : timeProvider.CreateTimer(_ => dispatch(Release), null, Settle, Timeout.InfiniteTimeSpan);
        }
    }

    private void Release()
    {
        lock (gate)
        {
            settleTimer?.Dispose();
            settleTimer = null;
            capTimer?.Dispose();
            capTimer = null;
        }

        if (Pan is not null)
        {
            Pan.Hold = false;
        }

        if (Tilt is not null)
        {
            Tilt.Hold = false;
        }

        OnPropertyChanged(nameof(PositionDisplay));
    }

    private void OnMovingChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(IsMoving));
        OnPropertyChanged(nameof(ShowHome));
        OnPropertyChanged(nameof(PositionDisplay));

        if (Pan is { Hold: true } || Tilt is { Hold: true })
        {
            ArmGrace();
        }
    }

    public void Detach()
    {
        if (Moving is not null)
        {
            Moving.PropertyChanged -= OnMovingChanged;
        }

        lock (gate)
        {
            commitTimer?.Dispose();
            commitTimer = null;
            settleTimer?.Dispose();
            settleTimer = null;
            capTimer?.Dispose();
            capTimer = null;
        }

        if (Pan is not null)
        {
            Pan.Hold = false;
        }

        if (Tilt is not null)
        {
            Tilt.Hold = false;
        }
    }
}
