using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class PreferencesApiConfigurationStore : IApiConfigurationStore
{
    private const string BaseUrlKey = "reeve.api.base-url";

    public Task<string?> GetBaseUrlAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Preferences.Default.Get<string?>(BaseUrlKey, null));
    }

    public Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(BaseUrlKey, baseUrl);
        return Task.CompletedTask;
    }
}
