using Reeve.Domain.Entities;

namespace Reeve.Application.Abstractions;

public interface ITokenService
{
    AccessTokenEnvelope IssueAccessToken(User user, IReadOnlyCollection<string> roles, IReadOnlyCollection<string> permissions, DateTimeOffset issuedAtUtc);

    BootstrapPasswordChangeTokenEnvelope IssueBootstrapPasswordChangeToken(User user, DateTimeOffset issuedAtUtc);

    Guid ValidateBootstrapPasswordChangeToken(string token);
}

public sealed record AccessTokenEnvelope(string Token, DateTimeOffset ExpiresAtUtc);

public sealed record BootstrapPasswordChangeTokenEnvelope(string Token, DateTimeOffset ExpiresAtUtc);
