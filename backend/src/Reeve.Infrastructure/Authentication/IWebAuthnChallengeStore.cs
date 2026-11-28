namespace Reeve.Infrastructure.Authentication;

public interface IWebAuthnChallengeStore
{
    string CreateEnrollmentChallenge(Guid userId, string friendlyName, string optionsJson);

    WebAuthnEnrollmentChallengeEntry? ConsumeEnrollmentChallenge(string token);

    string CreateAssertionChallenge(string parentTotpChallengeToken, Guid userId, string primaryMethod, string optionsJson);

    WebAuthnAssertionChallengeEntry? ConsumeAssertionChallenge(string parentTotpChallengeToken);
}

public sealed record WebAuthnEnrollmentChallengeEntry(
    Guid UserId,
    string FriendlyName,
    string OptionsJson);

public sealed record WebAuthnAssertionChallengeEntry(
    string ParentTotpChallengeToken,
    Guid UserId,
    string PrimaryMethod,
    string OptionsJson);
