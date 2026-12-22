using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Serialization.Metadata;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

internal sealed class TestAdapter : IWorkloadSessionOwner, IWorkloadSessionObserver, IWorkloadClientTransportFactory, IAsyncDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly Guid workloadId;
    private readonly WorkloadSessionClient client;
    private readonly CancellationTokenSource stopping = new();
    private readonly ConcurrentQueue<AdapterCommand> received = new();
    private readonly ConcurrentQueue<LosableTransport> lost = new();
    private readonly Task running;
    private volatile LosableTransport? transport;
    private volatile int receivedBeforeThisSession;

    public TestAdapter(Guid workloadId, SiloGateway gateway)
    {
        this.workloadId = workloadId;
        Gateway = gateway;
        client = new WorkloadSessionClient(
            new WorkloadSessionOptions
            {
                GatewayUrl = gateway.AddressFor(workloadId),
                WorkloadToken = AdapterSilos.TokenOf(workloadId),
                InstanceId = workloadId.ToString(),
                AppVersion = "1.0.0",
                SpecHash = "spec-hash",
                BackoffBaseDelay = TimeSpan.FromMilliseconds(20),
                BackoffMaxDelay = TimeSpan.FromMilliseconds(200),
            },
            this,
            this,
            this);
        running = Task.Run(() => client.RunAsync(stopping.Token));
    }

    public SiloGateway Gateway { get; set; }

    public Func<AdapterCommand, CancellationToken, Task<AdapterCommandResponse>> Answer { get; set; } = (command, _) => Task.FromResult(Echo(command));

    public IReadOnlyList<AdapterCommand> Received => [.. received];

    public IReadOnlyList<AdapterCommand> ReceivedInThisSession => [.. received.Skip(receivedBeforeThisSession)];

    public static AdapterCommandResponse Echo(AdapterCommand command) => new(command.CorrelationId, Success: true, PayloadJson: command.PayloadJson);

    public Task ReceivesAsync(int count) =>
        Spin.UntilAsync(() => received.Count >= count, Generous, $"the adapter did not receive {count} commands");

    public void LoseConnection()
    {
        var losing = transport!;
        lost.Enqueue(losing);
        losing.Lose();
    }

    public bool Publish<T>(T payload, string dataKind, JsonTypeInfo<T> typeInfo) => client.PublishAsync(payload, dataKind, typeInfo);

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        await running;
        await client.DisposeAsync();
        foreach (var held in lost)
        {
            await held.ReleaseAsync();
        }

        stopping.Dispose();
    }

    IWorkloadClientTransport IWorkloadClientTransportFactory.Create() => transport = new LosableTransport(
        new ClientWebSocketTransportFactory(Gateway.AddressFor(workloadId), AdapterSilos.TokenOf(workloadId)).Create());

    void IWorkloadSessionObserver.OnSessionEstablished() => receivedBeforeThisSession = received.Count;

    ValueTask<SnapshotPayload> IWorkloadSessionOwner.BuildSnapshotAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new SnapshotPayload([], []));

    async ValueTask<AdapterCommandResponse> IWorkloadSessionOwner.HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        received.Enqueue(command);
        return await Answer(command, cancellationToken);
    }

    private sealed class LosableTransport(IWorkloadClientTransport socket) : IWorkloadClientTransport
    {
        private readonly TaskCompletionSource<byte[]?> loss = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Lose() => loss.TrySetException(new IOException("The connection was lost."));

        public ValueTask ReleaseAsync() => socket.DisposeAsync();

        public Task ConnectAsync(CancellationToken cancellationToken) => socket.ConnectAsync(cancellationToken);

        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken) => socket.SendAsync(utf8Frame, cancellationToken);

        public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken) =>
            await await Task.WhenAny(socket.ReceiveAsync(CancellationToken.None), loss.Task).WaitAsync(cancellationToken);

        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken) =>
            loss.Task.IsCompleted ? Task.CompletedTask : socket.CloseAsync(status, reason, cancellationToken);

        public ValueTask DisposeAsync() => loss.Task.IsCompleted ? ValueTask.CompletedTask : socket.DisposeAsync();
    }
}
