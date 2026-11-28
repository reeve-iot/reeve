using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.TestHost;

namespace Reeve.Api.IntegrationTests;

internal static class HubTestTransport
{
    public static void UseTestServer(this HttpConnectionOptions options, TestServer server)
    {
        options.Transports = HttpTransportType.WebSockets;
        options.HttpMessageHandlerFactory = _ => server.CreateHandler();
        options.WebSocketFactory = async (context, cancellationToken) =>
        {
            var socketClient = server.CreateWebSocketClient();
            if (options.AccessTokenProvider is { } tokenProvider && await tokenProvider() is { Length: > 0 } token)
            {
                socketClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + token;
            }

            return await socketClient.ConnectAsync(context.Uri, cancellationToken);
        };
    }
}
