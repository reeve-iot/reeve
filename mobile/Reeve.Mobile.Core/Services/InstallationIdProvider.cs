using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class InstallationIdProvider(
    ISecureTokenStorage secureStorage,
    IInstallationIdFallbackStore fallbackStore) : IInstallationIdProvider
{
    internal const string StorageKey = "reeve.installationId";

    private readonly SemaphoreSlim gate = new(1, 1);
    private string? cached;

    public async Task<string?> GetAsync(CancellationToken cancellationToken = default)
    {
        if (cached is not null)
        {
            return cached;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            return cached ??= await ReadAsync(cancellationToken) ?? await MintAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        string? stored = null;
        try
        {
            stored = await secureStorage.GetAsync(StorageKey, cancellationToken);
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(stored))
        {
            return stored;
        }

        try
        {
            var fallback = await fallbackStore.GetInstallationIdAsync();
            return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> MintAsync(CancellationToken cancellationToken)
    {
        var minted = Guid.NewGuid().ToString("N");
        var persisted = false;

        try
        {
            await secureStorage.SetAsync(StorageKey, minted, cancellationToken);
            persisted = true;
        }
        catch
        {
        }

        try
        {
            await fallbackStore.SetInstallationIdAsync(minted);
            persisted = true;
        }
        catch
        {
        }

        return persisted ? minted : null;
    }
}
