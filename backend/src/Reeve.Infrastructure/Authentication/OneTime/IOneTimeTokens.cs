namespace Reeve.Infrastructure.Authentication.OneTime;

public interface IOneTimeTokens
{
    Task PutAsync(string purpose, string token, byte[] payload, TimeSpan lifetime, CancellationToken cancellationToken = default);

    Task<byte[]?> PeekAsync(string purpose, string token, CancellationToken cancellationToken = default);

    Task<byte[]?> TakeAsync(string purpose, string token, CancellationToken cancellationToken = default);

    Task<OneTimeAttempt?> AttemptAsync(string purpose, string token, CancellationToken cancellationToken = default);
}

public sealed record OneTimeAttempt(byte[] Payload, int Attempts);
