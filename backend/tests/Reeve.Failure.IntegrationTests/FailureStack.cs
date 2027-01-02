using System.Diagnostics;

namespace Reeve.Failure.IntegrationTests;

public sealed class FailureStack : IAsyncLifetime
{
    private static readonly TimeSpan Healthy = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OneChange = TimeSpan.FromSeconds(3);

    private readonly string logDirectory =
        Environment.GetEnvironmentVariable("FAILURE_LOG_DIR") ?? Path.Combine(AppContext.BaseDirectory, "failure-logs");

    private bool switchIsOn;
    private LiveConnection? live;

    internal ComposeStack Compose { get; } = new();

    internal Household Household { get; } = new();

    internal int LiveInterruptions => live!.Interruptions;

    public async ValueTask InitializeAsync()
    {
        var setup = new Scenario(_ => { });
        try
        {
            await Compose.StartAsync();
            await BackendsReadyAsync(setup);
            await Household.SetUpAsync(setup);
            live = Household.NewLiveConnection();
            await live.OpenAsync(CancellationToken.None);
        }
        catch
        {
            await ComposeStack.WriteLogsAsync(Path.Combine(logDirectory, "setup"));
            await DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (live is not null)
            await live.DisposeAsync();
        Household.Dispose();
        await Compose.RemoveAsync();
    }

    internal async Task RunAsync(string name, string needs, ITestOutputHelper output, Func<Scenario, Task> scenario)
    {
        var report = new Scenario(output.WriteLine);
        try
        {
            await Compose.CompleteAsync();
            await BackendsReadyAsync(report);
            await report.WaitFor("before: the switch reacts", Healthy, SwitchReactsAsync);
            await AutomationRunsAsync(report, "before: the automation runs", DateTimeOffset.UtcNow, Healthy);
            await scenario(report);
            report.Report($"PASS {name}");
        }
        catch
        {
            report.Report($"FAIL {name}, needs: {needs}");
            await ComposeStack.WriteLogsAsync(Path.Combine(logDirectory, name));
            throw;
        }
    }

    internal Task BackendReadyAsync(Scenario report, string backend) =>
        report.WaitFor($"{backend} is ready", Healthy, async cancellationToken =>
        {
            await Household.Client.GetStringAsync(new Uri(ComposeStack.Backends[backend], "/health/ready"), cancellationToken);
            return true;
        });

    internal Task AutomationRunsAsync(
        Scenario report, string what, DateTimeOffset since, TimeSpan limit, Stopwatch? clock = null) =>
        report.WaitFor(what, limit, async cancellationToken =>
            (await Household.AutomationRunsAsync(since, cancellationToken)).Count > 0, clock);

    internal async Task<bool> SwitchReactsAsync(CancellationToken cancellationToken)
    {
        switchIsOn = !switchIsOn;
        var change = live!.SwitchChange(Household.SwitchId, switchIsOn);
        await Household.SwitchAsync(switchIsOn, cancellationToken);
        try
        {
            await change.WaitAsync(OneChange, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            throw new TimeoutException("the command was accepted, but the live connection showed no change", exception);
        }

        return true;
    }

    private async Task BackendsReadyAsync(Scenario report)
    {
        foreach (var backend in ComposeStack.Backends.Keys)
            await BackendReadyAsync(report, backend);
    }
}
