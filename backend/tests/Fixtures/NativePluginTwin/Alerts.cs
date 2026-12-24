using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace NativePluginTwin;

public sealed class TwinAlertSubscriber : ISystemAlertSubscriber, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Readable = new(JsonSerializerOptions.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IPluginHostServices host;
    private readonly CancellationTokenSource stopping = new();
    private Task watching = Task.CompletedTask;
    private RepairsIssueRaisedEvent? farewell;

    public TwinAlertSubscriber(IPluginHostServices host)
    {
        this.host = host;
        host.Logger.LogInformation("subscribed with {Permissions}", string.Join(", ", host.GrantedPermissions));
    }

    public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        switch (alert.Code)
        {
            case "record":
                host.Logger.LogInformation("{Alert}", JsonSerializer.Serialize(
                    new SortedDictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["issueId"] = alert.IssueId,
                        ["pluginInstanceId"] = alert.PluginInstanceId,
                        ["code"] = alert.Code,
                        ["severity"] = alert.Severity,
                        ["message"] = alert.Message,
                        ["fixHint"] = alert.FixHint,
                        ["repairFlowId"] = alert.RepairFlowId,
                        ["raisedAtUtc"] = alert.RaisedAtUtc,
                    },
                    Readable));
                break;
            case "ask":
                host.Logger.LogInformation("{Message} with {Permissions}", alert.Message, string.Join(", ", host.GrantedPermissions));
                break;
            case "audit":
                foreach (var action in alert.Message.Split(' '))
                {
                    await host.AuditSink.WriteAsync(action, "alert", cancellationToken: ct);
                }

                break;
            case "later":
                _ = LaterAsync(alert.Message);
                break;
            case "watch":
                watching = WatchAsync();
                break;
            case "wait":
                host.Logger.LogInformation("waiting: {Name}", alert.Message);
                await Task.Delay(Timeout.Infinite, ct);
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
        await stopping.CancelAsync();
        await watching;
        stopping.Dispose();
        host.Logger.LogInformation("unsubscribed");
        if (farewell is not null)
        {
            throw TwinAlertFailures.Of(farewell.Severity, farewell.Message);
        }
    }

    private async Task LaterAsync(string actions)
    {
        foreach (var action in actions.Split(' '))
        {
            await host.AuditSink.WriteAsync(action, "alert", cancellationToken: CancellationToken.None);
        }

        host.Logger.LogInformation("later is over");
    }

    private async Task WatchAsync()
    {
        await Task.Delay(Timeout.Infinite, stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await host.AuditSink.WriteAsync("last", "alert", cancellationToken: CancellationToken.None);
        host.Logger.LogInformation("stopped watching");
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
    public TwinPanickingAlertSubscriber() => throw TwinAlertFailures.Of("panic", "The plugin panicked.");

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

internal static class TwinAlertFailures
{
    public static Exception Of(string kind, string message) =>
        kind switch
        {
            "operation" => new InvalidOperationException(message),
            "argument" => new ArgumentException(message),
            "unsupported" => new NotSupportedException(message),
            _ => new IOException(message),
        };
}
