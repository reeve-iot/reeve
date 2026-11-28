using System.Net;
using Microsoft.AspNetCore.SignalR.Client;

namespace Reeve.Mobile.Core.Abstractions;

public interface IDeviceHubConnection : IAsyncDisposable
{
    HubConnectionState State { get; }

    void On<T>(string methodName, Action<T> handler);

    Task StartAsync(CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);

    string? ConnectionId { get; }

    Task InvokeAsync(string methodName, object? argument, CancellationToken cancellationToken);

    event Action? Reconnected;

    event Action<Exception?>? Reconnecting;

    event Action<Exception?>? Closed;
}

public interface IDeviceHubConnectionFactory
{
    IDeviceHubConnection Create(Uri hubUrl, CookieContainer cookies);
}
