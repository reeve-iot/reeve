namespace Reeve.Application.Authentication;

public interface IPasswordVerifier
{
    Task<bool> VerifyAsync(Guid userId, string password, CancellationToken cancellationToken = default);
}
