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

public static class RepositoryCredentialHostFormat
{
    private const string Label = "[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?";

    private const string Port = "(?:6553[0-5]|655[0-2][0-9]|65[0-4][0-9]{2}|6[0-4][0-9]{3}|[1-5][0-9]{4}|[1-9][0-9]{0,3})";

    private const string HostAndPort = Label + "(?:\\." + Label + ")*(?::" + Port + ")?";

    public const string Pattern = "^ *(?:[Hh][Tt][Tt][Pp][Ss]?://" + HostAndPort + "/?|" + HostAndPort + ") *$";

    public const string Rule = "The host must be a host name (gitlab.example.org), a host and port (gitlab.example.org:8443) or an http or https URL with no path (https://gitlab.example.org).";
}

/// <summary>Stores a PAT for a single host (e.g. <c>github.com</c>, a self-hosted GitLab domain). A credential is
/// attached only to a repository or index on that host; the GitHub hosts count as one.</summary>
public sealed record CreateRepositoryCredentialRequest(
    [Required] [StringLength(253)] [NoControlCharacters] [RegularExpression(RepositoryCredentialHostFormat.Pattern, ErrorMessage = RepositoryCredentialHostFormat.Rule)] string Host,
    [Required] [StringLength(200)] [NoControlCharacters] string Label,
    [Required] [StringLength(512)] string Token);
