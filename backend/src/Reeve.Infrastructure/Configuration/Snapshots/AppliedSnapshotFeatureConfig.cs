using Reeve.Application.Configuration;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed class AppliedSnapshotFeatureConfig<TConfig>(
    string feature,
    bool managed,
    Func<IConfigView<AppliedSnapshotState>> resolveView,
    Func<Func<TConfig?>> resolveVersionZero) : IFeatureConfig<TConfig>
    where TConfig : class
{
    private readonly Lazy<IConfigView<AppliedSnapshotState>> view = new(resolveView, LazyThreadSafetyMode.PublicationOnly);
    private readonly Lazy<Func<TConfig?>> versionZero = new(resolveVersionZero, LazyThreadSafetyMode.PublicationOnly);

    public string Feature { get; } = feature;

    public bool IsManaged => managed;

    public TConfig? TryGet()
    {
        if (!managed) return versionZero.Value();
        if (view.Value.TryGet() is not { } state) return null;
        return state.Features.TryGetValue(Feature, out var installed) ? installed.Record as TConfig : versionZero.Value();
    }

    public void EnsureWritable()
    {
        if (managed) throw new FeatureManagedException(Feature);
    }
}
