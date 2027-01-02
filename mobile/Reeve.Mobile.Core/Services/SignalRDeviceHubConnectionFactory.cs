using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class SignalRDeviceHubConnectionFactory : IDeviceHubConnectionFactory
{
    public IDeviceHubConnection Create(Uri hubUrl, CookieContainer cookies)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.SkipNegotiation = true;
                options.Transports = HttpTransportType.WebSockets;
                options.WebSocketFactory = (context, cancellationToken) => OpenAsync(context.Uri, cookies, cancellationToken);
            })
            .AddJsonProtocol(options => TolerantDeviceWire.Apply(options.PayloadSerializerOptions))
            .Build();

        return new SignalRDeviceHubConnection(connection);
    }

    private static async ValueTask<WebSocket> OpenAsync(Uri uri, CookieContainer cookies, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.Cookies = cookies;
        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch (Exception ex)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            if (status is HttpStatusCode.Unauthorized)
            {
                throw new HttpRequestException("The hub refused the session.", ex, status);
            }

            throw;
        }
    }

    private sealed class SignalRDeviceHubConnection : IDeviceHubConnection
    {
        private readonly HubConnection connection;

        public SignalRDeviceHubConnection(HubConnection connection)
        {
            this.connection = connection;
            connection.Closed += error =>
            {
                Closed?.Invoke(error);
                return Task.CompletedTask;
            };
        }

        public event Action<Exception?>? Closed;

        public HubConnectionState State => connection.State;

        public Task InvokeAsync(string methodName, object? argument, CancellationToken cancellationToken) =>
            connection.InvokeAsync(methodName, argument, cancellationToken);

        public void On<T>(string methodName, Action<T> handler) => connection.On(methodName, handler);

        public void On(string methodName, Action handler) => connection.On(methodName, handler);

        public Task StartAsync(CancellationToken cancellationToken) => connection.StartAsync(cancellationToken);

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
