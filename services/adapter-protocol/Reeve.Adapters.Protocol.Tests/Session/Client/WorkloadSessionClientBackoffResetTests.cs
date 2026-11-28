using System.Collections.Concurrent;
using System.Net.WebSockets;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public sealed class WorkloadSessionClientBackoffResetTests
{
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly TimeSpan BackoffCap = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Sessions_the_gateway_closes_right_after_they_open_keep_climbing_the_backoff()
    {
        var attempts = await AttemptsAfterSessionsLastingAsync(TimeSpan.FromSeconds(1));

        attempts.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task A_session_that_served_for_the_backoff_cap_resets_the_backoff()
    {
        var attempts = await AttemptsAfterSessionsLastingAsync(BackoffCap);

        attempts.Should().Equal(1, 1, 1);
    }

    private static async Task<IReadOnlyList<int>> AttemptsAfterSessionsLastingAsync(TimeSpan sessionLength)
    {
        var time = new FakeTimeProvider();
        var observer = new ReconnectObserver();
        var options = new WorkloadSessionOptions
        {
            GatewayUrl = new Uri($"ws://in-memory/ws/workloads/{Instance}"),
            WorkloadToken = "rwt_test-token",
            InstanceId = Instance.ToString(),
            AppVersion = "1.0.0",
            SpecHash = "sha256:deadbeef",
            Protocol = new ProtocolRange("1", "1"),
            BackoffMaxDelay = BackoffCap,
            Time = time
        };
        using var cts = new CancellationTokenSource();

        Task RecordDelay(TimeSpan _, CancellationToken __)
        {
            if (observer.Attempts.Count >= 3)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        }

        await using var client = new WorkloadSessionClient(
            options, new ClosingTransportFactory(() => time.Advance(sessionLength)), new TestSessionOwner(), observer, delay: RecordDelay);

        await client.RunAsync(cts.Token);

        return observer.Attempts.Take(3).ToList();
    }

    private sealed class ReconnectObserver : IWorkloadSessionObserver
    {
        public ConcurrentQueue<int> Attempts { get; } = new();

        public void OnReconnectScheduled(int attempt, TimeSpan delay) => Attempts.Enqueue(attempt);
    }

    private sealed class ClosingTransportFactory(Action serve) : IWorkloadClientTransportFactory
    {
        public IWorkloadClientTransport Create() => new ClosingTransport(serve);
    }

    private sealed class ClosingTransport(Action serve) : IWorkloadClientTransport
    {
        private int receives;

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref receives) == 1)
            {
                return Task.FromResult<byte[]?>(SessionProtocol.SerializeToUtf8Bytes(
                    SessionProtocol.CreateHelloAck(new HelloAckFrame(new ProtocolRange("1", "1"), 30, Guid.NewGuid().ToString()))));
            }

            serve();
            return Task.FromResult<byte[]?>(null);
        }

        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
