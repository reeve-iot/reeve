using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin
{
    private async Task Fetch(CancellationToken cancellationToken)
    {
        if (_host.TryGet<IHttpEgress>() is not { } egress)
        {
            Probe("no-http-egress");
            return;
        }

        using var client = egress.CreateHttpClient();
        try
        {
            using var response = await client.GetAsync(Setting("http", ""), cancellationToken);
            Probe($"fetch {(int)response.StatusCode}");
        }
        catch (Exception exception)
        {
            Probe($"fetch {exception.GetType().Name}");
        }
    }
}
