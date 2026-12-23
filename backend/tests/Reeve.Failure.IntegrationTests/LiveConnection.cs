using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Reeve.Failure.IntegrationTests;

internal sealed class LiveConnection : IAsyncDisposable
{
    private readonly HubConnection connection;
    private readonly BrowserReconnects reconnects = new();
    private readonly CancellationTokenSource leaving = new();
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
            .WithAutomaticReconnect(reconnects)
            .Build();
        connection.On<JsonObject>("deviceStateChanged", device => expected?.Offer(device));
        connection.Reconnecting += _ =>
        {
            Interlocked.Increment(ref interruptions);
            return Task.CompletedTask;
        };
        connection.Closed += _ => leaving.IsCancellationRequested ? Task.CompletedTask : OpenAgainAsync();
    }

    public int Interruptions => Volatile.Read(ref interruptions);

    public Task OpenAsync(CancellationToken cancellationToken) => connection.StartAsync(cancellationToken);

    public Task SwitchChange(Guid deviceId, bool isOn)
    {
        var next = new Expectation(deviceId, isOn);
        expected = next;
        return next.Seen;
    }

    public async ValueTask DisposeAsync()
    {
        await leaving.CancelAsync();
        await connection.DisposeAsync();
        leaving.Dispose();
    }

    // A backend that stops closes the connection for good, and the web app then opens a new one.
    private async Task OpenAgainAsync()
    {
        Interlocked.Increment(ref interruptions);
        for (var attempt = 0; !leaving.IsCancellationRequested; attempt++)
        {
            try
            {
                await Task.Delay(BrowserReconnects.DelayBefore(attempt), leaving.Token);
                await connection.StartAsync(leaving.Token);
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException or WebSocketException or IOException or OperationCanceledException)
            {
            }
        }
    }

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

        public static TimeSpan DelayBefore(long attempt) => TimeSpan.FromSeconds(Delays[Math.Min(attempt, Delays.Length - 1)]);

        public TimeSpan? NextRetryDelay(RetryContext context) => DelayBefore(context.PreviousRetryCount);
    }
}
