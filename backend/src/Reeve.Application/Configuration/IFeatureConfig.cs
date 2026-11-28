namespace Reeve.Application.Configuration;

public interface IFeatureConfig<TConfig> where TConfig : class
{
    string Feature { get; }

    bool IsManaged { get; }

    TConfig? TryGet();

    void EnsureWritable();
}
