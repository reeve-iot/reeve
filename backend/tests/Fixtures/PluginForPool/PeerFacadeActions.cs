using System.Text.Json;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class PeerFacadeActions : IFixtureFacadeActions
{
    public IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; } = new Dictionary<string, FixtureFacadeAction>
    {
        ["peers.list"] = context => Run(
            context,
            context.Config.ContainsKey("facade-arg") && context.ArgJson<PeerArg>().Background,
            _ => Task.FromResult<object?>(Peers(context).GetPeers().ToList())),
        ["peers.has"] = context => Task.FromResult<object?>(context.Host.TryGet<IPeerPluginInvoke>() is not null),
        ["peers.invoke"] = context =>
        {
            var request = context.ArgJson<PeerArg>();
            return Run(context, request.Background, token => Invoke(context, request, token));
        },
    };

    private static IPeerPluginInvoke Peers(FacadeContext context) => context.Host.TryGet<IPeerPluginInvoke>()!;

    private static async Task<object?> Invoke(FacadeContext context, PeerArg request, CancellationToken token) =>
        await Peers(context).InvokeAsync(request.PluginTypeId, request.Payload, request.InstanceId, token);

    private static Task<object?> Run(FacadeContext context, bool background, Func<CancellationToken, Task<object?>> call)
    {
        if (!background)
        {
            return call(context.Token);
        }

        var probe = context.Config["probe"];
        var gate = context.Config["facade-gate"];
        context.Background.Start(async token =>
        {
            try
            {
                FixtureGates.WaitForFile(gate, token);
                var result = await call(token);
                File.AppendAllText(probe, "facade-result:" + JsonSerializer.Serialize(result, JsonSerializerOptions.Web) + Environment.NewLine);
            }
            catch (Exception exception)
            {
                File.AppendAllText(probe, "facade-error:" + JsonSerializer.Serialize(new { type = exception.GetType().Name, message = exception.Message }, JsonSerializerOptions.Web) + Environment.NewLine);
            }
            finally
            {
                File.AppendAllText(probe, "background-done" + Environment.NewLine);
            }
        });
        return Task.FromResult<object?>("scheduled");
    }

    private sealed record PeerArg(string PluginTypeId = "", string Payload = "", Guid? InstanceId = null, bool Background = false);
}
