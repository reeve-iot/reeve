using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class TwoFactorEnrollmentState : ITwoFactorEnrollmentState
{
    public bool IsPending { get; private set; }

    public string? Secret { get; private set; }

    public string? OtpAuthUri { get; private set; }

    public IReadOnlyList<string> BackupCodes { get; private set; } = [];

    public bool BackupCodesAcknowledged { get; private set; }

    public void Begin(string secret, string otpAuthUri, IReadOnlyList<string> backupCodes)
    {
        Secret = secret;
        OtpAuthUri = otpAuthUri;
        BackupCodes = [.. backupCodes];
        BackupCodesAcknowledged = false;
        IsPending = true;
    }

    public void AcknowledgeBackupCodes()
    {
        if (!IsPending)
        {
            return;
        }

        BackupCodesAcknowledged = true;
    }

    public void Clear()
    {
        Secret = null;
        OtpAuthUri = null;
        BackupCodes = [];
        BackupCodesAcknowledged = false;
        IsPending = false;
    }
}
