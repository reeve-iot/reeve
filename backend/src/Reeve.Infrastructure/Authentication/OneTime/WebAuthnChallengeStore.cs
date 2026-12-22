using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Authentication.OneTime;

public sealed class WebAuthnChallengeStore(IOneTimeTokens tokens, IOptions<WebAuthnOptions> options) : IWebAuthnChallengeStore
{
    private const string EnrollmentPurpose = "passkey-enrollment";
    private const string AssertionPurpose = "passkey-assertion";

    private readonly TimeSpan lifetime = TimeSpan.FromSeconds(options.Value.ChallengeTtlSeconds);

    public Task<string> CreateEnrollmentChallengeAsync(
        Guid userId, string friendlyName, string optionsJson, CancellationToken cancellationToken = default) =>
        tokens.IssueAsync(
            EnrollmentPurpose, new WebAuthnEnrollmentChallengeEntry(userId, friendlyName, optionsJson), lifetime, cancellationToken);

    public Task<WebAuthnEnrollmentChallengeEntry?> ConsumeEnrollmentChallengeAsync(
        string token, CancellationToken cancellationToken = default) =>
        tokens.TakeAsync<WebAuthnEnrollmentChallengeEntry>(EnrollmentPurpose, token, cancellationToken);

    public Task CreateAssertionChallengeAsync(
        string parentTotpChallengeToken,
        Guid userId,
        string primaryMethod,
        string optionsJson,
        CancellationToken cancellationToken = default) =>
        tokens.PutAsync(
            AssertionPurpose,
            parentTotpChallengeToken,
            new WebAuthnAssertionChallengeEntry(userId, primaryMethod, optionsJson),
            lifetime,
            cancellationToken);

    public Task<WebAuthnAssertionChallengeEntry?> ConsumeAssertionChallengeAsync(
        string parentTotpChallengeToken, CancellationToken cancellationToken = default) =>
        tokens.TakeAsync<WebAuthnAssertionChallengeEntry>(AssertionPurpose, parentTotpChallengeToken, cancellationToken);
}
