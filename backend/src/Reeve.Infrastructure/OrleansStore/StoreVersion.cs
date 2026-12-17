namespace Reeve.Infrastructure.OrleansStore;

public readonly record struct StoreVersion(string Value)
{
    public const int Revision = 1;

    public static StoreVersion Current { get; } = new($"{OrleansStoreScripts.Tag}+store.{Revision}");

    public override string ToString() => Value;
}
