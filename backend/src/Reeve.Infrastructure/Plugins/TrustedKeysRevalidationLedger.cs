using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.Plugins;

public interface ITrustedKeysRevalidationLedger
{
    Task<bool> HoldsAsync(TrustedKeysConfig config, CancellationToken cancellationToken);

    Task RecordAsync(TrustedKeysConfig config, CancellationToken cancellationToken);
}

internal sealed class RuntimeSettingsTrustedKeysRevalidationLedger(IServiceScopeFactory scopes) : ITrustedKeysRevalidationLedger
{
    internal const string SettingCategory = "plugins";
    internal const string SettingKey = "trusted_keys_revalidated";

    public async Task<bool> HoldsAsync(TrustedKeysConfig config, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>();
        var last = await settings.GetAsync<string>(SettingCategory, SettingKey, cancellationToken).ConfigureAwait(false);
        return string.Equals(last, ManagedTrustedKeys.Digest(config), StringComparison.Ordinal);
    }

    public async Task RecordAsync(TrustedKeysConfig config, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>();
        await settings.SetAsync(SettingCategory, SettingKey, ManagedTrustedKeys.Digest(config), sensitive: false, cancellationToken)
            .ConfigureAwait(false);
    }
}
