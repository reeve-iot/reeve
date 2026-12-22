namespace Reeve.Infrastructure.Authentication;

public interface IWebAuthnChallengeStore
{
    Task<string> CreateEnrollmentChallengeAsync(
        Guid userId, string friendlyName, string optionsJson, CancellationToken cancellationToken = default);

    Task<WebAuthnEnrollmentChallengeEntry?> ConsumeEnrollmentChallengeAsync(string token, CancellationToken cancellationToken = default);

    Task CreateAssertionChallengeAsync(
        string parentTotpChallengeToken,
        Guid userId,
        string primaryMethod,
        string optionsJson,
        CancellationToken cancellationToken = default);

    Task<WebAuthnAssertionChallengeEntry?> ConsumeAssertionChallengeAsync(
        string parentTotpChallengeToken, CancellationToken cancellationToken = default);
}

public sealed record WebAuthnEnrollmentChallengeEntry(
    Guid UserId,
    string FriendlyName,
    string OptionsJson);

public sealed record WebAuthnAssertionChallengeEntry(
    Guid UserId,
    string PrimaryMethod,
    string OptionsJson);
