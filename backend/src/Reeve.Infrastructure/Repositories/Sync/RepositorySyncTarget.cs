namespace Reeve.Infrastructure.Repositories.Sync;

public enum RepositorySyncKind
{
    Plugin,
    Blueprint,
    Widget,
    Index,
}

internal readonly record struct RepositorySyncTarget(RepositorySyncKind Kind, Guid RepositoryId)
{
    public string ToKey() => $"{Kind.ToString().ToLowerInvariant()}/{RepositoryId}";

    public static RepositorySyncTarget FromKey(string key)
    {
        var separator = key.IndexOf('/', StringComparison.Ordinal);
        return new RepositorySyncTarget(
            Enum.Parse<RepositorySyncKind>(key[..separator], ignoreCase: true),
            Guid.Parse(key[(separator + 1)..]));
    }
}
