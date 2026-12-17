namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed class PoolClientView(TimeProvider clock)
{
    private readonly Lock gate = new();

    private PoolRows rows = new PoolRows.Unread();

    private PoolLink link = PoolLink.Connecting;

    private PoolClientState state = new PoolClientState.Connecting();

    private DateTimeOffset since = clock.GetUtcNow();

    public PoolClientStatus Status
    {
        get
        {
            lock (gate)
            {
                return new PoolClientStatus(state, since);
            }
        }
    }

    public void SetRows(PoolRows next) => Update(() => rows = next);

    public void SetLink(PoolLink next) => Update(() => link = next);

    private void Update(Action change)
    {
        lock (gate)
        {
            change();
            var next = PoolClientState.Of(rows, link);
            since = next.Fault == state.Fault ? since : clock.GetUtcNow();
            state = next;
        }
    }
}
