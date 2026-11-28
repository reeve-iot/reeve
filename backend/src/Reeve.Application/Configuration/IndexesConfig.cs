using System.Text.Json.Serialization;

namespace Reeve.Application.Configuration;

public sealed class IndexToken(string value)
{
    [JsonIgnore]
    public string Value { get; } = value;

    public override string ToString() => "[redacted]";
}

public sealed record IndexConfig(
    Guid Id,
    string Name,
    string Url,
    string Branch,
    int Priority,
    bool Enabled,
    Guid? CredentialId,
    string? Key = null,
    [property: JsonIgnore] IndexToken? Token = null);

public sealed record IndexesConfig(IReadOnlyList<IndexConfig> Indexes)
{
    public IReadOnlyList<IndexConfig> EnabledByPriority() =>
        Indexes.Where(i => i.Enabled).OrderByDescending(i => i.Priority).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public bool Declares(Guid indexId) => Indexes.Any(i => i.Id == indexId);
}

public static class IndexesFeature
{
    public static void EnsureNotOwnedByDeclared(this IFeatureConfig<IndexesConfig> indexes, Guid? ownerIndexId)
    {
        if (ownerIndexId is { } id && indexes.IsManaged && indexes.TryGet() is { } config && config.Declares(id))
            indexes.EnsureWritable();
    }

    public static void EnsureNotOwnedByAnyIndex(this IFeatureConfig<IndexesConfig> indexes, Guid? ownerIndexId)
    {
        if (ownerIndexId is not null && indexes.IsManaged)
            indexes.EnsureWritable();
    }
}
