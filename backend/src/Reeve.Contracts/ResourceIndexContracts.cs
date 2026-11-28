using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>A configured publisher index (HACS-style) that fans out to many resources.</summary>
public sealed record ResourceIndexDto(
    Guid Id,
    string Name,
    string Url,
    string Branch,
    int Priority,
    Guid? CredentialId,
    bool Enabled,
    string? ETag,
    DateTimeOffset? LastGeneratedAtUtc,
    DateTimeOffset? LastSyncedAtUtc,
    string? LastSyncError,
    int EntryCount,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAtUtc);

public sealed record AddResourceIndexRequest(
    [Required] [StringLength(200)] [NoControlCharacters] string Name,
    [Required] [StringLength(2048)] [NoControlCharacters] string Url,
    [StringLength(200)] [NoControlCharacters] string? Branch,
    int? Priority,
    Guid? CredentialId);

public sealed record UpdateResourceIndexRequest(
    [StringLength(200)] [NoControlCharacters] string? Name,
    [StringLength(2048)] [NoControlCharacters] string? Url,
    [StringLength(200)] [NoControlCharacters] string? Branch,
    int? Priority,
    Guid? CredentialId,
    bool? ClearCredential,
    bool? Enabled);
