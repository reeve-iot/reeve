using System.Net;
using System.Net.Sockets;
using MQTTnet.Channel;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins.Mqtt;

internal sealed class GuardedMqttStreamProvider(SsrfGuard guard, PluginConnectPolicy policy) : IMqttClientStreamProvider
{
    public async Task<Stream> ConnectAsync(EndPoint brokerEndPoint, CancellationToken cancellationToken)
    {
        var (host, port) = brokerEndPoint switch
        {
            DnsEndPoint dns => (dns.Host, dns.Port),
            IPEndPoint ip => (ip.Address.ToString(), ip.Port),
            _ => throw new NotSupportedException($"An MQTT broker endpoint of type {brokerEndPoint.GetType().Name} is not supported."),
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(guard.ConnectTimeout);
        try
        {
            var socket = await guard.ConnectCheckedAsync(host, port, policy, deadline.Token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The MQTT broker {host}:{port} did not accept a connection within {guard.ConnectTimeout}.");
        }
    }
}
