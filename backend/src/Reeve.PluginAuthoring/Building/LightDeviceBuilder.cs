using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Building;

/// <summary>Fluent builder for a canonical <see cref="LightDevice"/> from already-mapped canonical values.
/// Inputs must already be canonical — run vendor payloads through <see cref="Values.ToggleMap"/>/<see cref="Units.UnitConverters"/> first.</summary>
public sealed class LightDeviceBuilder : CanonicalDeviceBuilderBase<LightDeviceBuilder>
{
    private bool _isOn;
    private int? _brightnessPercent;
    private int? _colorTemperatureKelvin;
    private ColorValue? _color;
    private string? _effect;
    private bool? _musicMode;
    private string? _musicEffect;
    private double? _transition;
    private string? _colorMode;
    private int? _effectSpeed;

    internal LightDeviceBuilder(Guid id, string sourceId, string friendlyName)
        : base(id, sourceId, friendlyName)
    {
    }

    /// <summary>Sets the on/off state (Toggle, <c>light.isOn</c>).</summary>
    public LightDeviceBuilder IsOn(bool isOn)
    {
        _isOn = isOn;
        return this;
    }

    /// <summary>Marks the light on (shorthand for <c>IsOn(true)</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public LightDeviceBuilder On() => IsOn(true);

    /// <summary>Marks the light off (shorthand for <c>IsOn(false)</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public LightDeviceBuilder Off() => IsOn(false);

    /// <summary>Sets brightness as canonical percent 0-100 (<c>light.brightness</c>). Convert a vendor 0-254
    /// value with <see cref="Units.UnitConverters.VendorBrightnessToPercent(double, int)"/> first.</summary>
    public LightDeviceBuilder WithBrightnessPercent(int? percent)
    {
        _brightnessPercent = percent;
        return this;
    }

    /// <summary>Sets colour temperature as canonical kelvin (<c>light.colorTemperature</c>). Convert vendor
    /// mireds with <see cref="Units.UnitConverters.MiredsToKelvin(double)"/> first.</summary>
    public LightDeviceBuilder WithColorTemperatureKelvin(int? kelvin)
    {
        _colorTemperatureKelvin = kelvin;
        return this;
    }

    /// <summary>Sets the canonical colour value (Color, <c>light.color</c>).</summary>
    public LightDeviceBuilder WithColor(ColorValue? color)
    {
        _color = color;
        return this;
    }

    /// <summary>Sets the active effect name (Text, <c>light.effect</c>).</summary>
    public LightDeviceBuilder WithEffect(string? effect)
    {
        _effect = effect;
        return this;
    }

    /// <summary>Sets transition time as canonical seconds (<c>light.transition</c>) — a write-oriented hint
    /// passed alongside commands to control fade duration.</summary>
    public LightDeviceBuilder WithTransition(double? seconds)
    {
        _transition = seconds;
        return this;
    }

    /// <summary>Sets the active colour mode (OpenEnum, <c>light.colorMode</c>) — mirrors HA's <c>color_mode</c>
    /// vocabulary (rgb/rgbw/rgbww/color_temp/hs/xy/white/onoff/brightness). Typically read-only.</summary>
    public LightDeviceBuilder WithColorMode(string? colorMode)
    {
        _colorMode = colorMode;
        return this;
    }

    /// <summary>Sets effect speed as canonical percent 0-100 (<c>light.effectSpeed</c>).</summary>
    public LightDeviceBuilder WithEffectSpeedPercent(int? percent)
    {
        _effectSpeed = percent;
        return this;
    }

    /// <summary>Sets whether the light's own microphone music mode is running (<c>light.musicMode</c>).</summary>
    public LightDeviceBuilder WithMusicMode(bool? on)
    {
        _musicMode = on;
        return this;
    }

    /// <summary>Sets the selected music effect (OpenEnum, <c>light.musicEffect</c>) — the driver supplies
    /// the option list.</summary>
    public LightDeviceBuilder WithMusicEffect(string? effect)
    {
        _musicEffect = effect;
        return this;
    }

    /// <summary>Builds the canonical <see cref="LightDevice"/>.</summary>
    /// <returns>A real <see cref="LightDevice"/> instance carrying the configured canonical values.</returns>
    public LightDevice Build() =>
        new(Id, SourceId, FriendlyName, OnlineValue, LastUpdateUtcValue,
            _isOn, _brightnessPercent, _colorTemperatureKelvin, _color, _effect, UnmappedOrNull,
            _transition, _colorMode)
        { EffectSpeed = _effectSpeed, MusicMode = _musicMode, MusicEffect = _musicEffect };
}
