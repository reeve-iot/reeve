namespace Reeve.Application.Devices;

public sealed record SwitchChannel(int Index, string Name, string StateKey, bool IsOn);
public sealed record SwitchBacklight(string StateKey, bool Enabled, string? Color = null);
public sealed record PowerOnBehavior(string StateKey, string Mode, IReadOnlyCollection<string> AllowedValues);
public sealed record LightColor(int Red, int Green, int Blue);
public sealed record OutletChannel(int Index, string Name, string StateKey, bool IsOn);
public sealed record PowerMetrics(double PowerWatts, double VoltageVolts, double? CurrentAmperes, double? EnergyKWh);
public sealed record CoverState(string StateKey, int Position, bool? Moving);
