namespace Reeve.Mobile.Core.Abstractions;

public interface ITwoFactorEnrollmentState
{
    bool IsPending { get; }

    string? Secret { get; }

    string? OtpAuthUri { get; }

    IReadOnlyList<string> BackupCodes { get; }

    bool BackupCodesAcknowledged { get; }

    void Begin(string secret, string otpAuthUri, IReadOnlyList<string> backupCodes);

    void AcknowledgeBackupCodes();

    void Clear();
}
