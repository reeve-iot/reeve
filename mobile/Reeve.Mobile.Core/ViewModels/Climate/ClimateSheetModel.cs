using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Core.ViewModels.Climate;

public sealed class ClimateSheetModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(800);

    public static readonly TimeSpan SettleHold = TimeSpan.FromSeconds(6);

    public static readonly TimeSpan NoticeLifetime = TimeSpan.FromSeconds(8);

    private readonly Func<Guid, DeviceCommandValue, Task<ClimateSendResult>> send;
    private readonly TimeProvider time;
    private readonly TimeSpan quiet;
    private readonly TimeSpan settle;
    private readonly Action<string> background;
    private readonly Func<bool> isShown;
    private ClimateSurface? surface;
    private Guid deviceId;
    private ClimateReport? report;
    private string notice = string.Empty;
    private CancellationTokenSource? noticeTimer;

    private object stage = new();

    public ClimateSheetModel(
        Func<Guid, DeviceCommandValue, Task<ClimateSendResult>> send,
        TimeProvider? time = null,
        TimeSpan? quiet = null,
        TimeSpan? settle = null,
        Action<string>? background = null,
        Func<bool>? isShown = null)
    {
        this.send = send;
        this.time = time ?? TimeProvider.System;
        this.quiet = quiet ?? QuietPeriod;
        this.settle = settle ?? SettleHold;
        this.background = background ?? (_ => { });
        this.isShown = isShown ?? (() => true);
    }

    public ClimateSetpoint? Setpoint { get; private set; }

    public bool HasSetpoint => Setpoint is not null;

    public IReadOnlyList<ClimateSetpoint> Numbers { get; private set; } = [];

    public bool HasNumbers => Numbers.Count > 0;

    public string? ReadOnlyTarget => report?.ReadOnlyTargetText;

    public bool HasReadOnlyTarget => !string.IsNullOrEmpty(ReadOnlyTarget);

    public string? CurrentText => report?.CurrentText;

    public bool HasCurrent => !string.IsNullOrEmpty(CurrentText);

    public string? Badge => report?.Badge;

    public bool HasBadge => !string.IsNullOrEmpty(Badge);

    public bool HasSummary => !HasSetpoint && (HasReadOnlyTarget || HasCurrent || HasBadge);

    public string? Readings => report?.ReadingsText;

    public bool HasReadings => !string.IsNullOrEmpty(Readings);

    public ClimateTint Tint => report?.Tint ?? ClimateTint.Neutral;

    public ClimateChoice? Modes { get; private set; }

    public bool HasModes => Modes is not null;

    public IReadOnlyList<ClimateChoice> Extras { get; private set; } = [];

    public bool HasExtras => Extras.Count > 0;

    public bool OffersFullControls => surface?.HasCriticalPart == true;

    public string Notice
    {
        get => notice;
        private set
        {
            if (SetProperty(ref notice, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => notice.Length > 0;

    public void Apply(ClimateSheetView view, Guid device, string? deviceName = null)
    {
        ArgumentNullException.ThrowIfNull(view);

        report = view.Report;
        if (surface?.Signature != view.Surface.Signature || deviceId != device)
        {
            Rebuild(view.Surface, device, deviceName ?? string.Empty);
        }

        Setpoint?.Report(view.Report.Target);
        foreach (var number in Numbers)
        {
            number.Report(view.Report.Numbers is { } values && values.TryGetValue(number.Key, out var value) ? value : null);
        }

        Modes?.Report(view.Report.Tokens);
        foreach (var extra in Extras)
        {
            extra.Report(view.Report.Tokens);
        }

        RaiseSummary();
    }

    public void Flush()
    {
        Setpoint?.Flush();
        foreach (var number in Numbers)
        {
            number.Flush();
        }

        Modes?.Flush();
        foreach (var extra in Extras)
        {
            extra.Flush();
        }
    }

    public void Clear()
    {
        if (surface is null)
        {
            return;
        }

        Release();
        surface = null;
        report = null;
        Setpoint = null;
        Numbers = [];
        Modes = null;
        Extras = [];
        SetNotice(null);
        RaiseControls();
        RaiseSummary();
    }

    public void Dispose()
    {
        Release();
        CancelNoticeTimer();
    }

    private void Rebuild(ClimateSurface next, Guid device, string name)
    {
        Release();
        surface = next;
        deviceId = device;
        var own = stage;
        Task<ClimateSendResult> Send(DeviceCommandValue value) => send(device, value);
        void Notify(string? message) => Route(own, name, message);

        Setpoint = next.Setpoint is { } spec ? new ClimateSetpoint(spec, Send, Notify, time, quiet, settle) : null;
        Numbers = next.Numbers.Select(number => new ClimateSetpoint(number, Send, Notify, time, quiet, settle)).ToArray();
        Modes = next.Mode is { } mode ? new ClimateChoice(mode, Send, Notify, time, settle) : null;
        Extras = next.Extras.Select(extra => new ClimateChoice(extra, Send, Notify, time, settle)).ToArray();

        RaiseControls();
    }

    private void Release()
    {
        Flush();
        stage = new();
        Setpoint?.Dispose();
        foreach (var number in Numbers)
        {
            number.Dispose();
        }

        Modes?.Dispose();
        foreach (var extra in Extras)
        {
            extra.Dispose();
        }
    }

    private void Route(object origin, string name, string? message)
    {
        if (ReferenceEquals(origin, stage) && isShown())
        {
            SetNotice(message);
        }
        else if (!string.IsNullOrEmpty(message))
        {
            background(name.Length == 0 ? message : $"{name}: {message}");
        }
    }

    private void SetNotice(string? message)
    {
        CancelNoticeTimer();
        Notice = message ?? string.Empty;
        if (!string.IsNullOrEmpty(message))
        {
            var source = noticeTimer = new CancellationTokenSource();
            _ = ExpireNoticeAsync(source.Token);
        }
    }

    private async Task ExpireNoticeAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(NoticeLifetime, time, token);
            Notice = string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelNoticeTimer()
    {
        var source = noticeTimer;
        noticeTimer = null;
        source?.Cancel();
        source?.Dispose();
    }

    private void RaiseControls()
    {
        OnPropertyChanged(nameof(Setpoint));
        OnPropertyChanged(nameof(HasSetpoint));
        OnPropertyChanged(nameof(Numbers));
        OnPropertyChanged(nameof(HasNumbers));
        OnPropertyChanged(nameof(Modes));
        OnPropertyChanged(nameof(HasModes));
        OnPropertyChanged(nameof(Extras));
        OnPropertyChanged(nameof(HasExtras));
        OnPropertyChanged(nameof(OffersFullControls));
    }

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(ReadOnlyTarget));
        OnPropertyChanged(nameof(HasReadOnlyTarget));
        OnPropertyChanged(nameof(CurrentText));
        OnPropertyChanged(nameof(HasCurrent));
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(HasBadge));
        OnPropertyChanged(nameof(HasSummary));
        OnPropertyChanged(nameof(Readings));
        OnPropertyChanged(nameof(HasReadings));
        OnPropertyChanged(nameof(Tint));
    }
}

public sealed class ClimateSetpoint : ObservableObject, IDisposable
{
    private readonly ClimateSetpointSpec spec;
    private readonly ClimateInput<double> input;
    private readonly DialGesture gesture;

    private double? aimed;

    internal ClimateSetpoint(
        ClimateSetpointSpec spec,
        Func<DeviceCommandValue, Task<ClimateSendResult>> send,
        Action<string?> notify,
        TimeProvider time,
        TimeSpan quiet,
        TimeSpan settle)
    {
        this.spec = spec;
        input = new ClimateInput<double>(
            (a, b) => Math.Abs(a - b) < 1e-6,
            value => send(DeviceCommandValue.Number(spec.Key, value)),
            notify,
            time,
            quiet,
            settle);
        input.PropertyChanged += (_, _) => RaiseValue();
        gesture = new DialGesture(
            () => input.BeginDrag(),
            angle =>
            {
                aimed = DialGeometry.ValueFor(angle, spec.Min, spec.Max, spec.Step);
                RaiseValue();
            },
            () =>
            {
                var chosen = aimed;
                aimed = null;
                input.EndDrag();
                if (chosen is double value)
                {
                    input.Change(value);
                }

                RaiseValue();
            },
            () =>
            {
                aimed = null;
                input.EndDrag();
                RaiseValue();
            });
        NudgeUpCommand = new RelayCommand(() => Nudge(1), () => IsControllable);
        NudgeDownCommand = new RelayCommand(() => Nudge(-1), () => IsControllable);
    }

    public string Key => spec.Key;

    public string Title => spec.Title;

    public double Minimum => spec.Min;

    public double Maximum => spec.Max;

    public double Step => spec.Step;

    public bool IsControllable => spec.IsControllable && !spec.IsCritical;

    public bool IsLocked => spec.IsControllable && spec.IsCritical;

    public bool ShowsStepper => IsControllable || IsLocked;

    public ICommand NudgeUpCommand { get; }

    public ICommand NudgeDownCommand { get; }

    public bool HasValue => aimed is not null || input.HasValue;

    public double Value => aimed ?? input.Shown;

    public double Fraction => HasValue ? DialGeometry.Fraction(Value, spec.Min, spec.Max) : 0d;

    public string Text => HasValue ? Format(Value) : CanonicalValueFormatter.Missing;

    public void Nudge(int direction)
    {
        if (!IsControllable)
        {
            return;
        }

        var from = input.HasValue ? input.Shown : spec.Min;
        input.Change(DialGeometry.Snap(from + (direction * spec.Step), spec.Min, spec.Max, spec.Step));
    }

    public void TouchDown(double x, double y)
    {
        if (IsControllable)
        {
            gesture.Down(x, y);
        }
    }

    public void TouchMove(double x, double y) => gesture.Move(x, y);

    public void TouchUp(double x, double y) => gesture.Up(x, y);

    public void TouchCancel() => gesture.Cancel();

    internal void Flush()
    {
        gesture.Cancel();
        input.Flush();
    }

    internal void Report(double? target)
    {
        if (target is double value)
        {
            input.Report(value);
        }
    }

    public void Dispose() => input.Dispose();

    private void RaiseValue()
    {
        OnPropertyChanged(nameof(HasValue));
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(Fraction));
        OnPropertyChanged(nameof(Text));
    }

    private string Format(double value) => spec.Unit is "celsius" or "fahrenheit" or "kelvin"
        ? CanonicalValueFormatter.NumberValue(value, spec.Unit) + "°"
        : CanonicalValueFormatter.Number(value, spec.Unit);
}

public sealed class ClimateChoice : ObservableObject, IDisposable
{
    private readonly ClimateChoiceSpec spec;
    private readonly ClimateInput<string> input;
    private readonly Func<string?, string?, bool> same;
    private string? readOnlyToken;

    internal ClimateChoice(
        ClimateChoiceSpec spec,
        Func<DeviceCommandValue, Task<ClimateSendResult>> send,
        Action<string?> notify,
        TimeProvider time,
        TimeSpan settle)
    {
        this.spec = spec;
        same = spec.Key == ClimateKeys.Mode
            ? ClimateWords.SameMode
            : (Func<string?, string?, bool>)((a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        input = new ClimateInput<string>(
            (a, b) => same(a, b),
            token => send(spec.Kind == CapabilityKind.OpenEnum
                ? DeviceCommandValue.OpenEnum(spec.Key, token)
                : DeviceCommandValue.Enum(spec.Key, token)),
            notify,
            time,
            TimeSpan.Zero,
            settle);
        Options = spec.Options.Select(option => new ClimateOption(option, IsControllable, Select)).ToArray();
        input.PropertyChanged += (_, _) => Mark();
    }

    public string Key => spec.Key;

    public string Title => spec.Title;

    public bool IsControllable => spec.IsControllable && !spec.IsCritical;

    public IReadOnlyList<ClimateOption> Options { get; }

    public string ReadOnlyText => Options.Count == 0 && readOnlyToken is { } token ? CanonicalValueFormatter.Token(token, token) : string.Empty;

    public bool HasReadOnlyText => ReadOnlyText.Length > 0;

    public bool HasOptions => Options.Count > 0;

    public string? Selected => input.HasValue ? input.Shown : null;

    internal void Flush() => input.Flush();

    public void Select(string token)
    {
        if (IsControllable && Options.FirstOrDefault(option => string.Equals(option.Token, token, StringComparison.OrdinalIgnoreCase)) is { } option)
        {
            input.Change(option.Token);
        }
    }

    internal void Report(IReadOnlyDictionary<string, string> tokens)
    {
        if (tokens.TryGetValue(spec.Key, out var token))
        {
            readOnlyToken = token;
            input.Report(token);
        }
        else
        {
            readOnlyToken = null;
        }

        OnPropertyChanged(nameof(ReadOnlyText));
        OnPropertyChanged(nameof(HasReadOnlyText));
        Mark();
    }

    public void Dispose() => input.Dispose();

    private void Mark()
    {
        foreach (var option in Options)
        {
            option.IsSelected = input.HasValue && same(option.Token, input.Shown);
        }

        OnPropertyChanged(nameof(Selected));
    }
}

public sealed partial class ClimateOption : ObservableObject
{
    internal ClimateOption(ClimateOptionSpec spec, bool isControllable, Action<string> select)
    {
        Token = spec.Token;
        Display = spec.Display;
        GlyphKey = spec.GlyphKey;
        IsControllable = isControllable;
        SelectCommand = new RelayCommand(() => select(spec.Token), () => isControllable);
    }

    public string Token { get; }

    public string Display { get; }

    public string? GlyphKey { get; }

    public bool HasGlyph => GlyphKey is not null;

    public string Letter => Display.Length > 0 ? Display[..1].ToUpperInvariant() : string.Empty;

    public bool IsControllable { get; }

    public ICommand SelectCommand { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}
