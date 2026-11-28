using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Canonical electrical-metrics sub-object (all members read-only, canonical units); every
/// metric is optional since not every metered device reports every quantity.</summary>
public sealed record PowerSpec(
    [property: CanonicalUnit(CanonicalUnits.Watt)] double? Power = null,
    [property: CanonicalUnit(CanonicalUnits.WattHour)] double? Energy = null,
    [property: CanonicalUnit(CanonicalUnits.Volt), CanonicalRole(CapabilityRole.Reading)] double? Voltage = null,
    [property: CanonicalUnit(CanonicalUnits.Ampere)] double? Current = null);
