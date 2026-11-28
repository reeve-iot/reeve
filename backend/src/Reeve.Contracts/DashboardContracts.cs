using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public static class DashboardType
{
    public const string Personal = "personal";
    public const string Shared = "shared";
}

public sealed record UserDashboardResponse(
    Guid Id,
    string Name,
    string DefinitionJson,
    int SortOrder,
    DateTimeOffset UpdatedAtUtc)
{
    /// <summary>Widgets whose device or helper no longer exists; filled by the list read.</summary>
    public IReadOnlyList<MissingReferenceResponse> MissingReferences { get; init; } = [];
}

public sealed record SharedDashboardResponse(
    Guid Id,
    string Name,
    bool IsDefault,
    string DefinitionJson,
    DateTimeOffset UpdatedAtUtc)
{
    /// <summary>Widgets whose device or helper no longer exists; filled by the list read.</summary>
    public IReadOnlyList<MissingReferenceResponse> MissingReferences { get; init; } = [];
}

public sealed record UserTabEntryResponse(
    Guid DashboardId,
    string DashboardType,
    int SortOrder);

public sealed record CreateUserDashboardRequest(
    [StringLength(200)][NoControlCharacters] string Name,
    [UnboundedText("free-form JSON payload")] string DefinitionJson);

public sealed record UpdateUserDashboardRequest(
    [StringLength(200)][NoControlCharacters] string Name,
    [UnboundedText("free-form JSON payload")] string DefinitionJson,
    int SortOrder);

public sealed record CreateSharedDashboardRequest(
    [StringLength(200)][NoControlCharacters] string Name,
    [UnboundedText("free-form JSON payload")] string DefinitionJson);

public sealed record UpdateSharedDashboardRequest(
    [StringLength(200)][NoControlCharacters] string Name,
    [UnboundedText("free-form JSON payload")] string DefinitionJson);

public sealed record UpdateTabConfigRequest(
    IReadOnlyCollection<TabEntryDto> Tabs);

public sealed record TabEntryDto(
    Guid DashboardId,
    string DashboardType,
    int SortOrder);

public sealed record PinSharedDashboardRequest(
    Guid SharedDashboardId);
