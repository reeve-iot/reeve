using System.Text.Json;

namespace Reeve.Infrastructure.RuntimeSettings;

public interface IRuntimeSettingsStore
{
    Task<T?> GetAsync<T>(string category, string key, CancellationToken ct = default);

    Task SetAsync<T>(string category, string key, T value, bool sensitive = false, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, JsonElement>> GetCategoryAsync(string category, CancellationToken ct = default);

    Task DeleteAsync(string category, string key, CancellationToken ct = default);
}
