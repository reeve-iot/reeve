using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>A stored repository PAT, surfaced to operators as metadata only. The token itself is
/// write-only: accepted on create, never returned.</summary>
public sealed record RepositoryCredentialDto(
    Guid Id,
    string Host,
    string Label,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAtUtc);

/// <summary>Stores a PAT for a single host (e.g. <c>github.com</c>, a self-hosted GitLab domain). One
/// credential can authorize an index plus all the repositories it fans out to.</summary>
public sealed record CreateRepositoryCredentialRequest(
    [Required] [StringLength(253)] [NoControlCharacters] string Host,
    [Required] [StringLength(200)] [NoControlCharacters] string Label,
    [Required] [StringLength(512)] string Token);
