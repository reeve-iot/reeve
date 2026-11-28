using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Tests.Shared;

internal sealed class DbTrustedKeysSource(ReeveDbContext db) : ITrustedKeysSource
{
    public Task<TrustedKeysConfig> ReadAsync(CancellationToken cancellationToken = default) =>
        TrustedKeysConfigLoader.LoadAsync(db, cancellationToken);
}

internal sealed class FixedTrustedKeysSource(TrustedKeysConfig config) : ITrustedKeysSource
{
    public Task<TrustedKeysConfig> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(config);
}

internal sealed class TrustedKeysFeature(bool managed = false) : IFeatureConfig<TrustedKeysConfig>
{
    public string Feature => FeatureKeys.TrustedKeys;

    public bool IsManaged => managed;

    public TrustedKeysConfig? TryGet() => null;

    public void EnsureWritable()
    {
        if (managed) throw new FeatureManagedException(Feature);
    }
}
