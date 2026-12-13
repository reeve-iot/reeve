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

/// <summary>Stores a PAT scoped to one authority: a host name, <c>host:port</c>, or an https URL with no path.
/// The token is sent only to requests on that authority; a <c>github.com</c> scope also covers GitHub's API,
/// raw-content and archive hosts.</summary>
public sealed record CreateRepositoryCredentialRequest(
    [Required] [StringLength(253)] [NoControlCharacters] [RegularExpression(CredentialScopeFormat.Pattern)] string Host,
    [Required] [StringLength(200)] [NoControlCharacters] string Label,
    [Required] [StringLength(512)] string Token);
