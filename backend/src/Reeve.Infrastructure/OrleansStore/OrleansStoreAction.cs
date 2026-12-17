namespace Reeve.Infrastructure.OrleansStore;

public abstract record OrleansStoreAction
{
    private OrleansStoreAction()
    {
    }

    public sealed record Install : OrleansStoreAction;

    public sealed record Keep : OrleansStoreAction;

    public sealed record Recreate : OrleansStoreAction;

    public sealed record Refuse(string Reason) : OrleansStoreAction;
}
