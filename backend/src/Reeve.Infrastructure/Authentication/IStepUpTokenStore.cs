using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public interface IStepUpTokenStore
{
    string Mint(Guid userId, StepUpPurpose purpose);

    bool TryPeek(string token, Guid userId, StepUpPurpose purpose);

    bool TryRedeem(string token, Guid userId, StepUpPurpose purpose);
}

internal static class StepUpTokenConstants
{
    public static readonly TimeSpan Expiry = StepUpTokenLifetime.Value;
}
