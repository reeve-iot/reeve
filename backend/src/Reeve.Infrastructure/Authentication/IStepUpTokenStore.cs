using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public interface IStepUpTokenStore
{
    Task<string> MintAsync(Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default);

    Task<bool> TryPeekAsync(string token, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default);

    Task<bool> TryRedeemAsync(string token, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default);
}

internal static class StepUpTokenConstants
{
    public static readonly TimeSpan Expiry = StepUpTokenLifetime.Value;
}
