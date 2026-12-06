using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class EgressFacadeActions : IFixtureFacadeActions
{
    public IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; } = new Dictionary<string, FixtureFacadeAction>
    {
        ["egress.hold"] = context =>
        {
            if (context.Host.TryGet<IHttpEgress>() is not { } egress)
            {
                return Task.FromResult<object?>("no-http-egress");
            }

            var client = egress.CreateHttpClient();
            _ = Task.Run(async () =>
            {
                try
                {
                    using var response = await client.GetAsync(context.Config["http"], CancellationToken.None);
                    context.Probe($"held-fetch:{(int)response.StatusCode}");
                }
                catch (Exception exception)
                {
                    context.Probe($"held-fetch:{exception.GetType().Name}");
                }
                finally
                {
                    client.Dispose();
                }
            });
            return Task.FromResult<object?>("holding");
        },
    };
}
