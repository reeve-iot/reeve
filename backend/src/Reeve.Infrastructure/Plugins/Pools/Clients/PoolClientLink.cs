namespace Reeve.Infrastructure.Plugins.Pools.Clients;

internal sealed class PoolClientLink(PoolClientView view)
{
    private readonly Lock gate = new();
    private bool started;
    private bool gateways;

    public void Gateways(bool connected)
    {
        lock (gate)
        {
            gateways = connected;
            Report();
        }
    }

    public void Started()
    {
        lock (gate)
        {
            started = true;
            Report();
        }
    }

    private void Report() => view.SetLink((started, gateways) switch
    {
        (true, true) => new PoolLink.Connected(),
        _ => new PoolLink.Connecting(),
    });
}
