using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>The in-memory mock WS workload-gateway: every (re)connect a <see cref="WorkloadSessionClient"/>
/// makes is answered in-process, so real reconnect + snapshot logic runs with no socket and no sleeps.</summary>
public sealed class MockWorkloadGateway : IWorkloadClientTransportFactory, IAsyncDisposable
{
    private readonly MockGatewayOptions options;
    private readonly Func<DateTimeOffset> clock;
    private readonly object gate = new();

    private int nextOrdinal;
    private MockGatewaySession? current;
    private Task? currentServerTask;
    private CancellationTokenSource? currentCts;
    private InMemoryDuplexTransport? currentPipe;

    public MockWorkloadGateway(MockGatewayOptions? options = null, Func<DateTimeOffset>? clock = null)
    {
        this.options = options ?? new MockGatewayOptions();
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Recorder = new GatewayFrameRecorder();
    }

    /// <summary>The shared record of everything the client sent + the HELLOs accepted. The assertion surface.</summary>
    public GatewayFrameRecorder Recorder { get; }

    /// <summary>The live server session (the most recent connection), or <c>null</c> before the first connect.</summary>
    public MockGatewaySession? CurrentSession
    {
        get { lock (gate) return current; }
    }

    /// <summary>How many connections the client has opened so far.</summary>
    public int ConnectionCount => Recorder.ConnectionCount;

    /// <inheritdoc />
    /// <remarks>Called by the client on each (re)connect. Spins up a fresh in-memory pipe + server session.</remarks>
    public IWorkloadClientTransport Create()
    {
        var pipe = new InMemoryDuplexTransport();
        var ordinal = Interlocked.Increment(ref nextOrdinal) - 1;
        var session = new MockGatewaySession(pipe.ServerEndpoint, options, Recorder, ordinal, clock);
        var cts = new CancellationTokenSource();
        var serverTask = Task.Run(() => session.RunAsync(cts.Token), CancellationToken.None);

        lock (gate)
        {
            current = session;
            currentServerTask = serverTask;
            currentCts = cts;
            currentPipe = pipe;
        }

        return pipe.ClientEndpoint;
    }

    /// <summary>Abruptly drops the current connection to exercise the client's reconnect + snapshot-on-reconnect path.</summary>
    public async Task ForceDisconnectAsync()
    {
        InMemoryDuplexTransport? pipe;
        CancellationTokenSource? cts;
        Task? serverTask;
        lock (gate)
        {
            pipe = currentPipe;
            cts = currentCts;
            serverTask = currentServerTask;
        }

        if (pipe is null)
        {
            return;
        }

        pipe.Disconnect();
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (serverTask is not null)
        {
            try
            {
                await serverTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    /// <summary>Sends a heartbeat from the current session (to test the client's heartbeat handling).</summary>
    public Task SendHeartbeatAsync(CancellationToken cancellationToken = default) =>
        RequireSession().SendHeartbeatAsync(cancellationToken);

    /// <summary>Sends a COMMAND from the current session; returns the sent messageId (for de-dup redelivery tests).</summary>
    public Task<string> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default) =>
        RequireSession().SendCommandAsync(command, cancellationToken);

    /// <summary>Re-sends a previously built envelope verbatim (same messageId) to test inbound de-dup.</summary>
    public Task SendRawAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default) =>
        RequireSession().SendRawAsync(envelope, cancellationToken);

    /// <summary>Sends a <c>reauth</c> frame from the current session.</summary>
    public Task SendReauthAsync(string? reason = null, CancellationToken cancellationToken = default) =>
        RequireSession().SendReauthAsync(reason, cancellationToken);

    private MockGatewaySession RequireSession() =>
        CurrentSession ?? throw new InvalidOperationException("No live mock-gateway session; the client has not connected yet.");

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? serverTask;
        lock (gate)
        {
            cts = currentCts;
            serverTask = currentServerTask;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (serverTask is not null)
        {
            try
            {
                await serverTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
