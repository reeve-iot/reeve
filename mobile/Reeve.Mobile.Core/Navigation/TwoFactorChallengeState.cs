namespace Reeve.Mobile.Core.Navigation;

public sealed class TwoFactorChallengeState
{
    public const string TotpMethod = "totp";

    public const string BackupCodeMethod = "backup_code";

    public const string WebAuthnMethod = "webauthn";

    public bool IsPending { get; private set; }

    public string? ChallengeToken { get; private set; }

    public IReadOnlyList<string> AvailableMethods { get; private set; } = [];

    public void Begin(string challengeToken, IReadOnlyList<string>? availableMethods)
    {
        IsPending = true;
        ChallengeToken = challengeToken;

        AvailableMethods = availableMethods is { Count: > 0 } ? [.. availableMethods] : [TotpMethod];
    }

    public void Clear()
    {
        IsPending = false;
        ChallengeToken = null;
        AvailableMethods = [];
    }
}
