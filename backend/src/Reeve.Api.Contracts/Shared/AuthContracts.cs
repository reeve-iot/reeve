using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Reeve.Contracts;

/// <summary>Represents device access permissions for a user.</summary>
public sealed record EffectiveDeviceAccessResponse(
    Guid DeviceId,
    bool CanView,
    bool CanControl,
    string ResolutionSource,
    string? OverrideMode,
    bool IsTimeRestricted = false,
    bool IsWithinAllowedWindow = true);
