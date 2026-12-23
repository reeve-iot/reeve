using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication.OneTime;

public sealed class StepUpTokenStore(IOneTimeTokens tokens) : IStepUpTokenStore
{
    private const string Purpose = "step-up";

    public Task<string> MintAsync(Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default) =>
        tokens.IssueAsync(Purpose, new StepUpProof(userId, purpose), StepUpTokenConstants.Expiry, cancellationToken);

    public async Task<bool> TryPeekAsync(
        string token, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default) =>
        !string.IsNullOrWhiteSpace(token)
        && await tokens.PeekAsync<StepUpProof>(Purpose, token, cancellationToken) == new StepUpProof(userId, purpose);

    public async Task<bool> TryRedeemAsync(
        string token, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default) =>
        !string.IsNullOrWhiteSpace(token)
        && await tokens.TakeAsync<StepUpProof>(Purpose, token, cancellationToken) == new StepUpProof(userId, purpose);

    private sealed record StepUpProof(Guid UserId, StepUpPurpose Purpose);
}
