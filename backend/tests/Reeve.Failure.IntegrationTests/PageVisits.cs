using System.Diagnostics;

namespace Reeve.Failure.IntegrationTests;

internal sealed class PageVisits : IAsyncDisposable
{
    private static readonly TimeSpan BetweenVisits = TimeSpan.FromMilliseconds(200);

    private readonly Scenario report;
    private readonly HttpClient client;
    private readonly string[] addresses;
    private readonly CancellationTokenSource stop = new();
    private readonly List<string> failures = [];
    private readonly Task visiting;
    private TimeSpan slowest;
    private int count;

    public PageVisits(Scenario report, HttpClient client, params string[] addresses)
    {
        this.report = report;
        this.client = client;
        this.addresses = addresses;
        visiting = VisitAsync();
    }

    public IReadOnlyList<string> Failures => failures;

    public TimeSpan Slowest => slowest;

    public async Task EndAsync()
    {
        if (stop.IsCancellationRequested)
            return;

        await stop.CancelAsync();
        await visiting;
        report.Report($"{count} requests of {string.Join(" and ", addresses)}: {failures.Count} failed, slowest {slowest.TotalSeconds:F1} s");
        foreach (var failure in failures.Take(10))
            report.Report($"  {failure}");
    }

    public async ValueTask DisposeAsync()
    {
        await EndAsync();
        stop.Dispose();
    }

    private async Task VisitAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            foreach (var address in addresses)
            {
                var elapsed = Stopwatch.StartNew();
                var problem = await GetAsync(address);
                count++;
                if (elapsed.Elapsed > slowest)
                    slowest = elapsed.Elapsed;
                if (problem is not null)
                    failures.Add($"{DateTimeOffset.UtcNow:HH:mm:ss} GET {address}: {problem} after {elapsed.Elapsed.TotalSeconds:F1} s");
            }

            await Task.WhenAny(Task.Delay(BetweenVisits, stop.Token));
        }
    }

    private async Task<string?> GetAsync(string address)
    {
        try
        {
            using var response = await client.GetAsync(address);
            return response.IsSuccessStatusCode ? null : $"{(int)response.StatusCode}";
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return exception.Message;
        }
    }
}
