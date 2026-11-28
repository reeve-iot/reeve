using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiSecureTokenStorage : ISecureTokenStorage
{
    public async Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await SecureStorage.Default.SetAsync(key, value);
    }

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            return await SecureStorage.Default.GetAsync(key);
        }
        catch
        {
            return null;
        }
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        SecureStorage.Default.Remove(key);
        return Task.CompletedTask;
    }
}
