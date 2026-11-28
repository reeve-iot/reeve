namespace Reeve.Application.Authentication;

public sealed record UsableProviderLink(Guid LinkId, Guid ProviderId, string ProviderName, string Issuer, string Subject);

public sealed record SignInMethodSnapshot(bool HasPassword, IReadOnlyList<UsableProviderLink> Providers);

public interface ISignInMethodReader
{
    Task<SignInMethodSnapshot> ReadAsync(Guid userId, CancellationToken cancellationToken = default);
}
