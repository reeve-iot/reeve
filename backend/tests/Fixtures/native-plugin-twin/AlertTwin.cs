using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

public sealed class TwinAlertSubscriber : ISystemAlertSubscriber, IAsyncDisposable
{
    private readonly IPluginHostServices host;
    private RepairsIssueRaisedEvent? farewell;

    public TwinAlertSubscriber(IPluginHostServices host)
    {
        this.host = host;
        host.AuditSink.WriteAsync("subscribed", "alert").GetAwaiter().GetResult();
    }

    public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        switch (alert.Code)
        {
            case "record":
                await host.AuditSink.WriteAsync("record", "alert", metadata: JsonSerializer.SerializeToElement(alert, JsonSerializerOptions.Web), cancellationToken: ct);
                break;
            case "steps":
                await StepsAsync(ct);
                break;
            case "log":
                Log();
                break;
            case "ask":
                await AskAsync(alert.Message, ct);
                break;
            case "wait":
                await WaitAsync(alert.Message, ct);
                break;
            case "fail":
                throw TwinAlertFailures.Of(alert.Severity, alert.Message);
            case "farewell":
                farewell = alert;
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        host.Logger.LogInformation("unsubscribed");
        if (farewell is { Severity: "say" } said)
        {
            await host.AuditSink.WriteAsync(said.Message, "alert");
        }
        else if (farewell is { } failing)
        {
            throw TwinAlertFailures.Of(failing.Severity, failing.Message);
        }
    }

    private async Task StepsAsync(CancellationToken ct)
    {
        await host.AuditSink.WriteAsync("first", "alert", cancellationToken: ct);
        host.Logger.LogInformation("between");
        await host.AuditSink.WriteAsync("second", "alert", cancellationToken: ct);
        await host.AuditSink.WriteAsync("third", "alert", cancellationToken: ct);
    }

    private void Log()
    {
        for (var level = LogLevel.Trace; level <= LogLevel.Critical; level++)
        {
            host.Logger.Log(level, "level {Level}", (int)level);
        }
    }

    private async Task AskAsync(string action, CancellationToken ct)
    {
        try
        {
            await host.AuditSink.WriteAsync(action, "alert", cancellationToken: ct);
        }
        catch (OperationCanceledException)
        {
            host.Logger.LogInformation("given up: {Action}", action);
            throw;
        }
    }

    private async Task WaitAsync(string name, CancellationToken ct)
    {
        host.Logger.LogInformation("waiting: {Name}", name);
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            host.Logger.LogInformation("cancelled: {Name}", name);
            throw;
        }
    }
}

public sealed class TwinFailingAlertSubscriber : ISystemAlertSubscriber
{
    public TwinFailingAlertSubscriber(IPluginHostServices host)
    {
        host.Logger.LogInformation("failing");
        throw TwinAlertFailures.Of("operation", "the subscriber does not start");
    }

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

public sealed class TwinPanickingAlertSubscriber : ISystemAlertSubscriber
{
    public TwinPanickingAlertSubscriber(IPluginHostServices host)
    {
        host.Logger.LogInformation("panicking");
        throw TwinAlertFailures.Of("panic", "the subscriber broke");
    }

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

public sealed class TwinAlertException(string message) : Exception(message);

internal static class TwinAlertFailures
{
    public static Exception Of(string kind, string message) =>
        kind switch
        {
            "operation" => new InvalidOperationException(message),
            "argument" => new ArgumentException(message),
            "unsupported" => new NotSupportedException(message),
            _ => new TwinAlertException(message),
        };
}
