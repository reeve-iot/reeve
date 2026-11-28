using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public abstract partial class DeviceControlRow : ObservableObject
{
    protected DeviceControlRow(string key, string label, CapabilityKind kind, bool isControllable)
    {
        Key = key;
        Label = label;
        Kind = kind;
        IsControllable = isControllable;
    }

    public string Key { get; }

    public string Label { get; }

    public CapabilityKind Kind { get; }

    public bool IsControllable { get; }

    public bool IsCritical { get; init; }

    public Action<DeviceCommandValue>? Edited { get; set; }
}

public partial class ToggleControlRow : DeviceControlRow
{
    private readonly Func<DeviceCommandValue, Task>? send;
    private bool suppress;

    public ToggleControlRow(string key, string label, bool isControllable, bool? isOn, Func<DeviceCommandValue, Task>? send)
        : base(key, label, CapabilityKind.Toggle, isControllable)
    {
        this.send = send;
        this.isOn = isOn ?? false;
        hasReport = isOn is not null;
    }

    [ObservableProperty]
    private bool isOn;

    [ObservableProperty]
    private bool hasReport;

    partial void OnIsOnChanged(bool value)
    {
        if (suppress || !IsControllable || send is null)
        {
            return;
        }

        _ = send(DeviceCommandValue.Toggle(Key, value));
    }

    public void SetStateSilently(bool? value)
    {
        suppress = true;
        IsOn = value ?? false;
        HasReport = value is not null;
        suppress = false;
    }
}

public partial class NumberControlRow : DeviceControlRow
{
    private readonly Func<DeviceCommandValue, Task>? send;

    public NumberControlRow(string key, string label, bool isControllable, double? min, double? max, double? step, string? unit, double value, Func<DeviceCommandValue, Task>? send, bool reported = true)
        : base(key, label, CapabilityKind.Number, isControllable)
    {
        this.send = send;
        Unit = unit;
        Step = step;

        if (min is double lo && max is double hi && hi > lo)
        {
            HasRange = true;
            HasDeclaredRange = true;
            Minimum = lo;
            Maximum = hi;
        }
        else if (DefaultDomainFor(unit) is { } fallback)
        {
            HasRange = true;
            HasDeclaredRange = false;
            Minimum = Math.Min(fallback.Min, Math.Floor(value));
            Maximum = Math.Max(fallback.Max, Math.Ceiling(value));
        }
        else
        {
            HasRange = false;
            HasDeclaredRange = false;
            Minimum = min ?? 0;
            Maximum = Math.Max(Minimum + 100, value);
        }

        this.value = HasRange ? Math.Clamp(value, Minimum, Maximum) : value;
        hasReport = reported;
        valueDisplay = reported ? CanonicalValueFormatter.Number(this.value, Unit) : CanonicalValueFormatter.Missing;
        draft = reported ? this.value.ToString(CultureInfo.CurrentCulture) : string.Empty;
        ownDraft = draft;
    }

    partial void OnDraftChanged(string value)
    {
        if (IsControllable && !writingDraft && TryParseDraft(value, out var typed))
        {
            Edited?.Invoke(DeviceCommandValue.Number(Key, HasRange ? Math.Clamp(typed, Minimum, Maximum) : typed));
        }
    }

    private static bool TryParseDraft(string text, out double typed)
        => (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out typed)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out typed))
           && double.IsFinite(typed);

    public void ResetDraft()
    {
        ownDraft = HasReport ? Value.ToString(CultureInfo.CurrentCulture) : string.Empty;
        WriteDraft(ownDraft);
    }

    private bool writingDraft;

    private void WriteDraft(string text)
    {
        writingDraft = true;
        try
        {
            Draft = text;
        }
        finally
        {
            writingDraft = false;
        }
    }

    public bool CanStepDown => NumberStepper.Target(this, -1) is not null;

    public bool CanStepUp => NumberStepper.Target(this, +1) is not null;

    private void NotifySteppers()
    {
        OnPropertyChanged(nameof(CanStepDown));
        OnPropertyChanged(nameof(CanStepUp));
    }

    private static (double Min, double Max)? DefaultDomainFor(string? unit) => unit switch
    {
        "celsius" => (10d, 30d),
        "fahrenheit" => (50d, 86d),
        "kelvin" => (283d, 303d),
        "percent" => (0d, 100d),
        _ => null,
    };

    public double Minimum { get; }

    public double Maximum { get; }

    public bool HasRange { get; }

    public bool HasDeclaredRange { get; }

    public bool ShowEntry => !HasRange;

    public double? Step { get; }

    public string? Unit { get; }

    [ObservableProperty]
    private double value;

    [ObservableProperty]
    private string valueDisplay;

    [ObservableProperty]
    private bool hasReport;

    [ObservableProperty]
    private string draft = string.Empty;

    [ObservableProperty]
    private bool draftRejected;

    partial void OnValueChanged(double value)
    {
        ValueDisplay = HasReport ? CanonicalValueFormatter.Number(value, Unit) : CanonicalValueFormatter.Missing;
        SeedDraft();
        NotifySteppers();
    }

    private string ownDraft = string.Empty;

    private void SeedDraft()
    {
        if (!string.Equals(Draft, ownDraft, StringComparison.Ordinal))
        {
            return;
        }

        ownDraft = HasReport ? Value.ToString(CultureInfo.CurrentCulture) : string.Empty;
        WriteDraft(ownDraft);
    }

    [RelayCommand]
    private Task CommitDraftAsync()
    {
        if (!double.TryParse(Draft, NumberStyles.Float, CultureInfo.CurrentCulture, out var typed)
            && !double.TryParse(Draft, NumberStyles.Float, CultureInfo.InvariantCulture, out typed))
        {
            ResetDraft();
            DraftRejected = true;
            return Task.CompletedTask;
        }

        DraftRejected = false;

        if (!double.IsFinite(typed))
        {
            ResetDraft();
            DraftRejected = true;
            return Task.CompletedTask;
        }

        Value = HasRange ? Math.Clamp(typed, Minimum, Maximum) : typed;
        return Commit();
    }

    [RelayCommand]
    private Task Commit()
    {
        return !IsControllable || send is null ? Task.CompletedTask : send(DeviceCommandValue.Number(Key, Value));
    }

    partial void OnHasReportChanged(bool value)
    {
        ValueDisplay = value ? CanonicalValueFormatter.Number(Value, Unit) : CanonicalValueFormatter.Missing;
        SeedDraft();
        NotifySteppers();
    }

    public bool Hold { get; set; }

    public void SetStateSilently(double? newValue)
    {
        if (Hold)
        {
            return;
        }

        if (newValue is double reported)
        {
            Value = HasRange ? Math.Clamp(reported, Minimum, Maximum) : reported;
        }

        HasReport = newValue is not null;
    }
}

public partial class EnumControlRow : DeviceControlRow
{
    private readonly Func<DeviceCommandValue, Task>? send;
    private readonly bool isOpenEnum;
    private bool suppress;

    public EnumControlRow(string key, string label, bool isControllable, IReadOnlyList<string> tokens, string? currentToken, bool isOpenEnum, Func<DeviceCommandValue, Task>? send)
        : base(key, label, isOpenEnum ? CapabilityKind.OpenEnum : CapabilityKind.Enum, isControllable)
    {
        this.send = send;
        this.isOpenEnum = isOpenEnum;
        Options = tokens.Select(token => new EnumOption(token, CanonicalValueFormatter.Token(token, token))).ToArray();
        selectedOption = Options.FirstOrDefault(option => option.Token.Equals(currentToken, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<EnumOption> Options { get; }

    [ObservableProperty]
    private EnumOption? selectedOption;

    partial void OnSelectedOptionChanged(EnumOption? value)
    {
        if (suppress || !IsControllable || value is null || send is null)
        {
            return;
        }

        _ = send(isOpenEnum
            ? DeviceCommandValue.OpenEnum(Key, value.Token)
            : DeviceCommandValue.Enum(Key, value.Token));
    }

    public void SetStateSilently(string? token)
    {
        suppress = true;
        SelectedOption = Options.FirstOrDefault(option => option.Token.Equals(token, StringComparison.OrdinalIgnoreCase));
        suppress = false;
    }

    public sealed record EnumOption(string Token, string Display);
}

public partial class TextControlRow : DeviceControlRow
{
    private readonly Func<DeviceCommandValue, Task>? send;

    public TextControlRow(string key, string label, bool isControllable, string? current, Func<DeviceCommandValue, Task>? send,
        CapabilityKind kind = CapabilityKind.Text)
        : base(key, label, kind, isControllable)
    {
        this.send = send;
        value = current ?? string.Empty;
    }

    private bool suppress;

    [ObservableProperty]
    private string value;

    partial void OnValueChanged(string value)
    {
        if (!suppress && IsControllable)
        {
            Edited?.Invoke(CurrentValue());
        }
    }

    private DeviceCommandValue CurrentValue() => Kind == CapabilityKind.OpenEnum
        ? DeviceCommandValue.OpenEnum(Key, Value)
        : DeviceCommandValue.Text(Key, Value);

    [RelayCommand]
    private Task Commit()
    {
        if (!IsControllable || send is null)
        {
            return Task.CompletedTask;
        }

        return send(CurrentValue());
    }

    public void SetStateSilently(string? newValue)
    {
        if (newValue is null)
        {
            return;
        }

        suppress = true;
        Value = newValue;
        suppress = false;
    }
}

public partial class ColorControlRow : DeviceControlRow
{
    private readonly Func<DeviceCommandValue, Task>? send;

    public ColorControlRow(
        string key,
        string label,
        bool isControllable,
        ColorValue? current,
        Func<DeviceCommandValue, Task>? send,
        bool supportsHueSaturation = false)
        : base(key, label, CapabilityKind.Color, isControllable)
    {
        this.send = send;
        SupportsHueSaturation = supportsHueSaturation;
        (hue, saturation) = HueSaturationOf(current);
        hex = ToHex();
    }

    public bool SupportsHueSaturation { get; }

    [ObservableProperty]
    private double hue;

    [ObservableProperty]
    private double saturation;

    [ObservableProperty]
    private string hex;

    private bool suppress;
    private bool hasPendingEdit;

    partial void OnHueChanged(double value) => OnSelectionChanged();

    partial void OnSaturationChanged(double value) => OnSelectionChanged();

    public void Pick(double hue, double saturation)
    {
        suppress = true;
        try
        {
            Hue = Math.Clamp(hue, 0d, 360d);
            Saturation = Math.Clamp(saturation, 0d, 100d);
        }
        finally
        {
            suppress = false;
        }

        OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        Hex = ToHex();
        if (!suppress && IsControllable)
        {
            hasPendingEdit = true;
            Edited?.Invoke(CurrentValue());
        }
    }

    private DeviceCommandValue CurrentValue()
    {
        var (red, green, blue) = ColorSpaces.HsToRgb(Hue, Saturation);
        return DeviceCommandValue.Color(
            Key,
            SupportsHueSaturation
                ? new ColorValue(red, green, blue, ColorModel.HueSaturation, Hue, Saturation)
                : new ColorValue(red, green, blue));
    }

    private string ToHex()
    {
        var (red, green, blue) = ColorSpaces.HsToRgb(Hue, Saturation);
        return $"#{red:X2}{green:X2}{blue:X2}";
    }

    [RelayCommand]
    private Task Apply()
    {
        if (!IsControllable || send is null)
        {
            return Task.CompletedTask;
        }

        hasPendingEdit = false;
        return send(CurrentValue());
    }

    public void BeginEdit() => hasPendingEdit = true;

    public void EndEdit() => hasPendingEdit = false;

    public void SetStateSilently(ColorValue? color)
    {
        if (color is null || hasPendingEdit)
        {
            return;
        }

        suppress = true;
        try
        {
            (Hue, Saturation) = HueSaturationOf(color);
        }
        finally
        {
            suppress = false;
        }

        Hex = ToHex();
    }

    private static (double Hue, double Saturation) HueSaturationOf(ColorValue? color) => color switch
    {
        null => (0d, 0d),
        { Hue: { } h, Saturation: { } s } => (Math.Clamp(h, 0d, 360d), Math.Clamp(s, 0d, 100d)),
        _ => ColorSpaces.RgbToHs(color.Red, color.Green, color.Blue),
    };
}

public sealed class ChannelControlRow : DeviceControlRow
{
    public ChannelControlRow(string key, string label, bool isControllable, IReadOnlyList<ToggleControlRow> gangs, bool hasFallbackNames = false)
        : base(key, label, CapabilityKind.Channel, isControllable)
    {
        Gangs = gangs;
        HasFallbackNames = hasFallbackNames;
    }

    public IReadOnlyList<ToggleControlRow> Gangs { get; }

    public bool HasFallbackNames { get; }

    public int ControllableGangCount => Gangs.Count(gang => gang.IsControllable);
}

public partial class ReadingControlRow : DeviceControlRow
{
    public ReadingControlRow(string key, string label, CapabilityKind kind, string valueDisplay, string? unit = null)
        : base(key, label, kind, isControllable: false)
    {
        this.valueDisplay = valueDisplay;
        Unit = unit;
    }

    public string? Unit { get; }

    [ObservableProperty]
    private string valueDisplay;

    public void SetStateSilently(string display) => ValueDisplay = display;
}
