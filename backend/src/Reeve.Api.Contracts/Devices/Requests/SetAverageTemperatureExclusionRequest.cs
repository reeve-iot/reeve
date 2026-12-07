using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts.Devices.Requests;

/// <summary>Keeps a device out of the room and home average temperature, or puts it back. Nullable and required, so an
/// omitted value is a 400 rather than a silent false.</summary>
public sealed record SetAverageTemperatureExclusionRequest([Required] bool? Exclude);
