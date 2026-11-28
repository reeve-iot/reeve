using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Building;

/// <summary>Fluent builder for a canonical <see cref="OutletDevice"/>: a possibly multi-gang metered plug
/// with per-channel on/off, optional per-channel power, and an optional device-level power aggregate.</summary>
public sealed class OutletDeviceBuilder : CanonicalDeviceBuilderBase<OutletDeviceBuilder>
{
    private readonly List<OutletChannel> _channels = [];
    private PowerSpec? _power;
    private bool? _backlight;
    private string? _powerOnBehavior;
    private string? _childLock;
    private string? _indicatorMode;

    internal OutletDeviceBuilder(Guid id, string sourceId, string friendlyName)
        : base(id, sourceId, friendlyName)
    {
    }

    /// <summary>Adds an outlet channel (gang) at an explicit zero-based index, its stable position within
    /// the device. Returns this builder, for chaining.</summary>
    public OutletDeviceBuilder AddChannel(int index, bool isOn, PowerSpec? power = null, string? label = null)
    {
        _channels.Add(new OutletChannel(index, isOn, power, label));
        return this;
    }

    /// <summary>Adds an outlet channel (gang) at the next sequential zero-based index (0, 1, 2, … in call
    /// order). Returns this builder, for chaining.</summary>
    public OutletDeviceBuilder AddChannel(bool isOn, PowerSpec? power = null, string? label = null) =>
        AddChannel(_channels.Count, isOn, power, label);

    /// <summary>Adds a pre-built <see cref="OutletChannel"/>. Returns this builder, for chaining.</summary>
    public OutletDeviceBuilder AddChannel(OutletChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channels.Add(channel);
        return this;
    }

    /// <summary>Sets the optional device-level power aggregate; <see langword="null"/> omits it.</summary>
    public OutletDeviceBuilder WithPower(PowerSpec? power)
    {
        _power = power;
        return this;
    }

    /// <summary>Sets the device-level power aggregate from individual canonical metrics — watts, watt-hours,
    /// volts, amperes; any combination may be supplied.</summary>
    public OutletDeviceBuilder WithPower(double? watts = null, double? wattHours = null, double? volts = null, double? amperes = null)
    {
        _power = new PowerSpec(watts, wattHours, volts, amperes);
        return this;
    }

    /// <summary>Sets the status-LED backlight on/off (canonical Toggle), or <see langword="null"/> to omit.</summary>
    public OutletDeviceBuilder WithBacklight(bool? backlight)
    {
        _backlight = backlight;
        return this;
    }

    /// <summary>Sets the power-on behaviour (canonical <see cref="PowerOnBehaviorTokens"/> Enum), or null to omit.</summary>
    public OutletDeviceBuilder WithPowerOnBehavior(string? token)
    {
        _powerOnBehavior = token;
        return this;
    }

    /// <summary>Sets the child-lock state (canonical <see cref="ChildLockTokens"/> Enum), or null to omit.</summary>
    public OutletDeviceBuilder WithChildLock(string? token)
    {
        _childLock = token;
        return this;
    }

    /// <summary>Sets the LED indicator mode (canonical OpenEnum — driver-supplied option), or null to omit.</summary>
    public OutletDeviceBuilder WithIndicatorMode(string? mode)
    {
        _indicatorMode = mode;
        return this;
    }

    /// <summary>Builds the canonical <see cref="OutletDevice"/>.</summary>
    /// <returns>A real <see cref="OutletDevice"/> instance with the configured channels and power.</returns>
    public OutletDevice Build() =>
        new(Id, SourceId, FriendlyName, OnlineValue, LastUpdateUtcValue,
            _channels.AsReadOnly(), _power, UnmappedOrNull,
            _backlight, _powerOnBehavior, _childLock, _indicatorMode);
}
