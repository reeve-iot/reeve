namespace Reeve.Application.Plugins;

public interface ITrustedKeysSource
{
    Task<TrustedKeysConfig> ReadAsync(CancellationToken cancellationToken = default);
}
