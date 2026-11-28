using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class PasskeyRecoveryCodeState : IPasskeyRecoveryCodeState
{
    public bool IsPending { get; private set; }

    public IReadOnlyList<string> BackupCodes { get; private set; } = [];

    public bool Acknowledged { get; private set; }

    public bool ReplacesPreviousCodes { get; private set; }

    public void Present(IReadOnlyList<string> backupCodes, bool replacesPreviousCodes = false)
    {
        if (backupCodes.Count == 0)
        {
            return;
        }

        BackupCodes = [.. backupCodes];
        Acknowledged = false;
        ReplacesPreviousCodes = replacesPreviousCodes;
        IsPending = true;
    }

    public void Acknowledge()
    {
        if (!IsPending)
        {
            return;
        }

        Acknowledged = true;
    }

    public void Clear()
    {
        BackupCodes = [];
        Acknowledged = false;
        ReplacesPreviousCodes = false;
        IsPending = false;
    }
}
