using System.Net;
using Microsoft.AspNetCore.SignalR.Client;

namespace Reeve.Mobile.Core.Abstractions;

public interface IDeviceHubConnection : IAsyncDisposable
{
    HubConnectionState State { get; }

    void On<T>(string methodName, Action<T> handler);

    void On(string methodName, Action handler);

    Task StartAsync(CancellationToken cancellationToken);

    Task InvokeAsync(string methodName, object? argument, CancellationToken cancellationToken);

    event Action<Exception?>? Closed;
}

public interface IDeviceHubConnectionFactory
{
    IDeviceHubConnection Create(Uri hubUrl, CookieContainer cookies);
}
