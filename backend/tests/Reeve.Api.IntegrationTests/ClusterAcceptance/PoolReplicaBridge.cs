using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Tests;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed partial class PoolReplicaBridge : IAsyncDisposable
{
    private const string BearerPrefix = "Bearer ";

    private const int RefusedWithoutStatus = StatusCodes.Status502BadGateway;

    private readonly LoopbackPoolGateway gateway;

    private PoolReplicaBridge(LoopbackPoolGateway gateway) => this.gateway = gateway;

    public Uri Address => gateway.Address;

    public static async Task<PoolReplicaBridge> StartAsync(TestServer replica) =>
        new(await LoopbackPoolGateway.StartServingAsync(connection => PumpAsync(replica, connection)));

    public ValueTask DisposeAsync() => gateway.DisposeAsync();

    private static async Task PumpAsync(TestServer replica, LoopbackPoolConnection connection)
    {
        var path = connection.Path;
        var bearer = connection.Authorization is { } header && header.StartsWith(BearerPrefix, StringComparison.Ordinal)
            ? header[BearerPrefix.Length..]
            : null;
        WebSocket upstream;
        try
        {
            upstream = await PoolDial.ConnectAsync(replica, path[PoolGatewayRoute.Prefix.Length..], bearer);
        }
        catch (InvalidOperationException refused)
        {
            await connection.RefuseAsync(StatusOf(refused));
            return;
        }

        await using var towardsBackend = WebSocketStream.Create(upstream, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        await using var towardsPool = await connection.AcceptAsync();
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(connection.Aborted);
        var fromPool = CopyAsync(towardsPool, towardsBackend, ended.Token);
        var fromBackend = CopyAsync(towardsBackend, towardsPool, ended.Token);
        await Task.WhenAny(fromPool, fromBackend);
        await ended.CancelAsync();
        await Task.WhenAll(fromPool, fromBackend);
        connection.Release();
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        try
        {
            await from.CopyToAsync(to, cancellationToken);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or WebSocketException or ObjectDisposedException)
        {
        }
    }

    private static int StatusOf(InvalidOperationException refused) =>
        StatusCode().Match(refused.Message) is { Success: true } found
            ? int.Parse(found.Value, System.Globalization.CultureInfo.InvariantCulture)
            : RefusedWithoutStatus;

    [GeneratedRegex(@"\b[1-5]\d\d\b")]
    private static partial Regex StatusCode();
}
