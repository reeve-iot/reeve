namespace Reeve.Application.Abstractions;

public interface ICooldownGate
{
    Task<bool> TryClaimAsync(string key, TimeSpan window, CancellationToken cancellationToken);
}
