namespace Reeve.Mobile.Core.Abstractions;

public interface IInstallationIdProvider
{
    Task<string?> GetAsync(CancellationToken cancellationToken = default);
}

public interface IInstallationIdFallbackStore
{
    Task<string?> GetInstallationIdAsync();

    Task SetInstallationIdAsync(string installationId);
}
