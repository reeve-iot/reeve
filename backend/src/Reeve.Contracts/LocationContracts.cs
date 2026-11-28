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

public sealed record UserLocationResponse(
    Guid UserId,
    double Latitude,
    double Longitude,
    double? Altitude,
    double? Accuracy,
    double? Speed,
    double? Heading,
    DateTimeOffset RecordedAtUtc,
    DeviceKind DeviceKind,
    string? ReporterLabel,
    Guid? LogicalDeviceId = null,
    string? DeviceLabel = null);

public sealed record UpdateUserLocationRequest(
    [Required] [Range(-90.0, 90.0)] double? Latitude,
    [Required] [Range(-180.0, 180.0)] double? Longitude,
    [Range(-12000.0, 100000.0)] double? Altitude,
    [Range(0.0, 100000.0)] double? Accuracy,
    [Range(-10000.0, 10000.0)] double? Speed,
    [Range(0.0, 360.0)] double? Heading,
    DateTimeOffset RecordedAtUtc,
    DeviceKind DeviceKind = DeviceKind.Phone,
    [StringLength(200)] [NoControlCharacters] string? ReporterLabel = null,
    [StringLength(200)] [NoControlCharacters] string? DeviceName = null,
    DateTimeOffset? SentAtUtc = null);

/// <summary>The <c>errorCode</c> a refused location report carries, so a client can tell a refusal from a
/// transient conflict that answers the same status.</summary>
public static class LocationErrorCodes
{
    /// <summary>409: the account already has its limit of location reporters and the report came from a new one.
    /// Deleting a presence device the account no longer uses frees a slot.</summary>
    public const string ReporterLimitReached = "location.reporter-limit";
}

/// <summary>Deliberately carries NO coordinates — those stay behind the <c>home.manage</c>-gated
/// <c>/api/locations/*</c> routes, out of canonical state, automations, and the Matter bridge export.</summary>
public sealed record DeviceLocationSubject(Guid UserId, DeviceKind DeviceKind, string? ReporterLabel);

/// <summary>Reserved <c>reporterLabel</c> query value naming the unlabelled reporter. An empty value cannot say
/// it: model binding turns <c>?reporterLabel=</c> into null, which every location route reads as "any reporter".</summary>
public static class ReporterLabels
{
    public const string Unlabelled = "__unlabelled__";

    /// <summary>Wire value to service filter. The reserved value becomes the empty label the read guards scope
    /// on; everything else passes through untouched, null included — that one still means "any reporter".</summary>
    public static string? ResolveFilter(string? reporterLabel) =>
        reporterLabel == Unlabelled ? string.Empty : reporterLabel;
}
