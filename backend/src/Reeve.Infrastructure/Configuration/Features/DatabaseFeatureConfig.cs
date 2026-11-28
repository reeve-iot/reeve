using Reeve.Application.Configuration;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Features;

internal sealed class DatabaseFeatureConfig<TConfig>(string feature, Func<IConfigView<TConfig>> resolveView) : IFeatureConfig<TConfig>
    where TConfig : class
{
    private readonly Lazy<IConfigView<TConfig>> view = new(resolveView, LazyThreadSafetyMode.PublicationOnly);

    public string Feature { get; } = feature;

    public bool IsManaged => false;

    public TConfig? TryGet() => view.Value.TryGet();

    public void EnsureWritable()
    {
    }
}
