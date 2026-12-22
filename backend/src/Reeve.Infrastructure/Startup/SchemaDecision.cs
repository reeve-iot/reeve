namespace Reeve.Infrastructure.Startup;

public sealed record SchemaMigrations(IReadOnlyCollection<string> Known, IReadOnlyCollection<string> Applied)
{
    public IEnumerable<string> Newer
    {
        get
        {
            var last = Known.Max(StringComparer.Ordinal);
            return Applied.Where(id => string.CompareOrdinal(id, last) > 0);
        }
    }

    public bool HasPending => Known.Except(Applied, StringComparer.Ordinal).Any();
}

public abstract record SchemaDecision
{
    private SchemaDecision()
    {
    }

    public sealed record NothingToDo : SchemaDecision;

    public sealed record Migrate : SchemaDecision;

    public sealed record NewerDatabase(IReadOnlyList<string> Ids) : SchemaDecision;

    public sealed record OthersAlive(IReadOnlyList<LiveBackend> Others) : SchemaDecision;

    public static SchemaDecision Decide(IReadOnlyCollection<SchemaMigrations> contexts, IReadOnlyList<LiveBackend> others)
    {
        var newer = contexts.SelectMany(context => context.Newer).ToList();
        if (newer.Count > 0)
        {
            return new NewerDatabase(newer);
        }

        if (!contexts.Any(context => context.HasPending))
        {
            return new NothingToDo();
        }

        return others.Count > 0 ? new OthersAlive(others) : new Migrate();
    }
}
