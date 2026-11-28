using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Tests.Repositories;

internal sealed class DeclaredIndexes(params IndexConfig[] indexes) : IFeatureConfig<IndexesConfig>
{
    private readonly IndexesConfig config = new(indexes);

    public string Feature => FeatureKeys.Indexes;

    public bool IsManaged => true;

    public IndexesConfig? TryGet() => config;

    public void EnsureWritable() => throw new FeatureManagedException(Feature);

    public static IndexConfig Index(string key, string? token = null, Guid? credentialId = null) =>
        new(ManagedIndexIdentity.RowId(key), key, $"https://github.com/{key}/index.json", "main", 0, true,
            credentialId ?? (token is null ? null : ManagedIndexIdentity.CredentialId(key)), key,
            token is null ? null : new IndexToken(token));
}
