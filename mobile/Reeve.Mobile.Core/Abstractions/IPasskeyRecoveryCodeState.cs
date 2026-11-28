namespace Reeve.Mobile.Core.Abstractions;

public interface IPasskeyRecoveryCodeState
{
    bool IsPending { get; }

    IReadOnlyList<string> BackupCodes { get; }

    bool Acknowledged { get; }

    bool ReplacesPreviousCodes { get; }

    void Present(IReadOnlyList<string> backupCodes, bool replacesPreviousCodes = false);

    void Acknowledge();

    void Clear();
}
