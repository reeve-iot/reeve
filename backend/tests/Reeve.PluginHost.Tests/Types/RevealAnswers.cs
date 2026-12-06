using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Types;

internal sealed class RevealAnswers
{
    private readonly object gate = new();
    private readonly List<BlockSecretRevealRequest> requests = [];
    private int inFlight;
    private int mostInFlight;

    public IReadOnlyDictionary<string, string>? Values { get; set; }

    public PoolCallException? Fault { get; set; }

    public PoolRig.Hold? Hold { get; set; }

    public int MostInFlight
    {
        get
        {
            lock (gate)
            {
                return mostInFlight;
            }
        }
    }

    public IReadOnlyList<BlockSecretRevealRequest> Requests
    {
        get
        {
            lock (gate)
            {
                return [.. requests];
            }
        }
    }

    public async Task<BlockSecretRevealResponse> AnswerAsync(BlockSecretRevealRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            requests.Add(request);
            inFlight++;
            mostInFlight = Math.Max(mostInFlight, inFlight);
        }

        try
        {
            if (Hold is { } hold)
            {
                await hold.PassAsync().WaitAsync(cancellationToken);
            }

            return Fault is { } fault ? throw fault : new BlockSecretRevealResponse(Values);
        }
        finally
        {
            lock (gate)
            {
                inFlight--;
            }
        }
    }
}
