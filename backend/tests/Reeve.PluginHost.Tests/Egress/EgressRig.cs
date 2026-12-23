using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.PluginHost.Tests.Egress;

internal sealed class EgressRig : IAsyncDisposable
{
    public const string Username = "instance-user";
    public const string Password = "instance-password";

    public EgressRig(Func<SocksConnection, SocksAnswer> decide, long maxResponseContentBufferBytes = 1_048_576, int connectTimeoutMs = 5000, System.Net.IPEndPoint? proxyAddress = null, string? proxyHost = null, Func<SocketsHttpHandler, HttpMessageHandler>? transport = null, IHostReplicas? replicas = null)
    {
        Socks = new RecordingSocksServer(decide);
        Settings = new PoolEgressSettings(proxyHost ?? proxyAddress?.Address.ToString() ?? "127.0.0.1", proxyAddress?.Port ?? Socks.Port, Username, Password, connectTimeoutMs, maxResponseContentBufferBytes);
        Calls = new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), Backend);
        Logger = Logs.CreateLogger("plugin");
        Trust = new PoolTlsTrust(InstanceId, Calls, Logger);
        Reports = new PoolTlsReports(InstanceId, Calls, Time, Logger);
        Egress = new PoolHttpEgress(InstanceId, Settings, Calls, replicas ?? NoHostReplicas.Instance, Logger, Trust, Reports, Time, transport: transport ?? PoolHttpEgress.SocketsTransport);
    }

    public Guid InstanceId { get; } = Guid.NewGuid();

    public EgressBackend Backend { get; } = new();

    public RecordingLoggerFactory Logs { get; } = new();

    public FakeTimeProvider Time { get; } = new();

    public RecordingSocksServer Socks { get; }

    public PoolEgressSettings Settings { get; }

    public HostCalls Calls { get; }

    public ILogger Logger { get; }

    public PoolTlsTrust Trust { get; }

    public PoolTlsReports Reports { get; }

    public PoolHttpEgress Egress { get; }

    public async ValueTask DisposeAsync()
    {
        await Egress.DisposeAsync();
        await Reports.DisposeAsync();
        Trust.Dispose();
        await Socks.DisposeAsync();
    }
}
