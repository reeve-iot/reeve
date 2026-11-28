namespace Reeve.Mobile.Core.Android;

public static class SensitiveClipScrub
{
    public const string TwoFactorClipLabel = "Reeve two-factor setup";

    public static bool ShouldClearAtSignOut(string? currentClipLabel) =>
        string.Equals(currentClipLabel, TwoFactorClipLabel, StringComparison.Ordinal);
}
