namespace Reeve.Mobile.Core.Services.Onboarding;

public sealed record CommissioningMetadata(
    string IpAddress,
    int Port,
    string Passcode,
    int VendorId,
    int ProductId,
    int DeviceType);

public sealed class CommissioningUnavailableException(string userMessage) : System.Exception(userMessage);

public interface ICommissioningBoundary
{
    Task<CommissioningMetadata> CommissionAsync(CancellationToken ct = default);
}
