using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Reeve.PluginHost.Tests.Python;

internal sealed class LampSimulator : IAsyncDisposable
{
    public const string Id = "4c1f";

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource ending = new();
    private readonly JsonObject state = new() { ["id"] = Id, ["name"] = "Desk lamp", ["on"] = false, ["brightness"] = 60 };
    private readonly Task serving;

    public LampSimulator()
    {
        listener.Start();
        serving = ServeAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public bool IsOn => state["on"]!.GetValue<bool>();

    public async ValueTask DisposeAsync()
    {
        await ending.CancelAsync();
        await serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        listener.Dispose();
        ending.Dispose();
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ending.Token);
            using var reader = new StreamReader(client.GetStream());
            var changes = JsonNode.Parse((await reader.ReadLineAsync(ending.Token))!)!.AsObject();
            foreach (var (name, value) in changes)
            {
                state[name] = value!.DeepClone();
            }

            await using var writer = new StreamWriter(client.GetStream());
            await writer.WriteLineAsync(state.ToJsonString().AsMemory(), ending.Token);
        }
    }
}
