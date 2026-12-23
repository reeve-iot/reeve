using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication.OneTime;

public sealed class OidcHandoffStore(IOneTimeTokens tokens) : IOidcHandoffStore
{
    private const string Purpose = "oidc-handoff";

    public Task<string> IssueAsync(OidcHandoffTicket ticket, CancellationToken cancellationToken = default) =>
        tokens.IssueAsync(Purpose, ticket, OidcHandoffDefaults.Ttl, cancellationToken);

    public async Task<OidcHandoffTicket> ResolveAndConsumeAsync(
        string handoffToken, string bindingVerifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handoffToken);

        var ticket = await tokens.TakeAsync<OidcHandoffTicket>(Purpose, handoffToken, cancellationToken);
        return ticket is not null && ChallengeBinding.Matches(bindingVerifier, ticket.BindingChallenge)
            ? ticket
            : throw new OidcHandoffInvalidException();
    }
}
