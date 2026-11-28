using System.Net;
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
                options.Cookies = cookies;
                options.SkipNegotiation = true;
                options.Transports = HttpTransportType.WebSockets;
            })
            .WithAutomaticReconnect(new DeviceHubRetryPolicy())
            .AddJsonProtocol(options => TolerantDeviceWire.Apply(options.PayloadSerializerOptions))
            .Build();

        return new SignalRDeviceHubConnection(connection);
    }

    private sealed class SignalRDeviceHubConnection : IDeviceHubConnection
    {
        private readonly HubConnection connection;

        public SignalRDeviceHubConnection(HubConnection connection)
        {
            this.connection = connection;
            connection.Reconnected += _ =>
            {
                Reconnected?.Invoke();
                return Task.CompletedTask;
            };
            connection.Reconnecting += error =>
            {
                Reconnecting?.Invoke(error);
                return Task.CompletedTask;
            };
            connection.Closed += error =>
            {
                Closed?.Invoke(error);
                return Task.CompletedTask;
            };
        }

        public event Action? Reconnected;

        public event Action<Exception?>? Reconnecting;

        public event Action<Exception?>? Closed;

        public HubConnectionState State => connection.State;

        public string? ConnectionId => connection.ConnectionId;

        public Task InvokeAsync(string methodName, object? argument, CancellationToken cancellationToken) =>
            connection.InvokeAsync(methodName, argument, cancellationToken);

        public void On<T>(string methodName, Action<T> handler) => connection.On(methodName, handler);

        public Task StartAsync(CancellationToken cancellationToken) => connection.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => connection.StopAsync(cancellationToken);

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
