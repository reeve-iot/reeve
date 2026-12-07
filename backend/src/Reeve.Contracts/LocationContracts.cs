using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public enum DeviceKind
{
    Phone,
    Car,
    Wearable,
    GpsTracker,
    External
}

/// <summary>Deliberately carries NO coordinates — those stay behind the <c>home.manage</c>-gated
/// <c>/api/locations/*</c> routes, out of canonical state, automations, and the Matter bridge export.</summary>
public sealed record DeviceLocationSubject(Guid UserId, DeviceKind DeviceKind, string? ReporterLabel);
