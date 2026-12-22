using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Reeve.Failure.IntegrationTests;

internal sealed class LiveConnection : IAsyncDisposable
{
    private readonly HubConnection connection;
    private volatile Expectation? expected;
    private int interruptions;

    public LiveConnection(Uri server, CookieContainer cookies)
    {
        connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server, "/hubs/devices"), options =>
            {
                options.Cookies = cookies;
                options.SkipNegotiation = true;
                options.Transports = HttpTransportType.WebSockets;
            })
            .WithAutomaticReconnect(new BrowserReconnects())
            .Build();
        connection.On<JsonObject>("deviceStateChanged", device => expected?.Offer(device));
        connection.Reconnecting += _ =>
        {
            Interlocked.Increment(ref interruptions);
            return Task.CompletedTask;
        };
    }

    public int Interruptions => Volatile.Read(ref interruptions);

    public Task OpenAsync(CancellationToken cancellationToken) => connection.StartAsync(cancellationToken);

    public Task SwitchChange(Guid deviceId, bool isOn)
    {
        var next = new Expectation(deviceId, isOn);
        expected = next;
        return next.Seen;
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();

    private sealed class Expectation(Guid deviceId, bool isOn)
    {
        private readonly TaskCompletionSource seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Seen => seen.Task;

        public void Offer(JsonObject device)
        {
            if (device["deviceId"]!.GetValue<Guid>() == deviceId && Household.IsSwitchedOn(device) == isOn)
                seen.TrySetResult();
        }
    }

    private sealed class BrowserReconnects : IRetryPolicy
    {
        private static readonly int[] Delays = [0, 1, 2, 5, 10];

        public TimeSpan? NextRetryDelay(RetryContext context) =>
            TimeSpan.FromSeconds(Delays[Math.Min(context.PreviousRetryCount, Delays.Length - 1)]);
    }
}
