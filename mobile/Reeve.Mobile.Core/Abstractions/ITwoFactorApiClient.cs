using Reeve.Contracts;

namespace Reeve.Mobile.Core.Abstractions;

public interface ITwoFactorApiClient
{
    Task<TotpStatusClientResponse> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<TotpEnrollClientResponse> BeginEnrollmentAsync(TotpEnrollRequest request, CancellationToken cancellationToken = default);

    Task ConfirmEnrollmentAsync(TotpVerifyEnrollmentRequest request, CancellationToken cancellationToken = default);

    Task DisableAsync(TotpDisableRequest request, CancellationToken cancellationToken = default);

    Task<BackupCodeRegenerateResponse> RegenerateBackupCodesAsync(BackupCodeRegenerateRequest request, CancellationToken cancellationToken = default);
}
