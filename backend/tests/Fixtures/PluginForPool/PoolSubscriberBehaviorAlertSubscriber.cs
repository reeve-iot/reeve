using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberBehaviorAlertSubscriber(IPluginHostServices host, ILoggerFactory loggerFactory, ILogger<PoolSubscriberBehaviorAlertSubscriber> logger) : ISystemAlertSubscriber
{
    public const string Audit = "audit";
    public const string Echo = "echo";
    public const string AuditAfterReturn = "audit-after-return";
    public const string Log = "log";
    public const string Throw = "throw";
    public const string WaitForCancel = "wait-for-cancel";
    public const string Shared = "shared";
    public const string Process = "process";

    public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        switch (alert.Code)
        {
            case Audit:
                await host.AuditSink.WriteAsync($"subscriber.{alert.Message}", "alert", cancellationToken: ct);
                break;
            case Echo:
                await host.AuditSink.WriteAsync("subscriber.echo", "alert", metadata: Members(alert), cancellationToken: ct);
                break;
            case AuditAfterReturn:
                _ = Task.Run(() => AuditAfterGateAsync(alert.Message), CancellationToken.None);
                break;
            case Log:
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("typed-logger:{Text}", alert.Message);
                }

                var factoryLogger = loggerFactory.CreateLogger("Fixture.Elsewhere");
                if (factoryLogger.IsEnabled(LogLevel.Information))
                {
                    factoryLogger.LogInformation("factory-logger:{Text}", alert.Message);
                }

                break;
            case Throw:
                throw new InvalidOperationException("Fixture: this subscriber throws, secret-in-the-message.");
            case WaitForCancel:
                await WaitForCancelAsync(alert.Message, ct);
                break;
            case Process:
                await host.AuditSink.WriteAsync($"subscriber.process-{Environment.ProcessId}", "alert", cancellationToken: ct);
                break;
            case Shared:
                await host.AuditSink.WriteAsync($"subscriber.shared-{PoolSharedCounter.Next()}", "alert", cancellationToken: ct);
                break;
        }
    }

    private static Dictionary<string, string?> Members(RepairsIssueRaisedEvent alert) => new()
    {
        ["IssueId"] = alert.IssueId.ToString(),
        ["PluginInstanceId"] = alert.PluginInstanceId.ToString(),
        ["Code"] = alert.Code,
        ["Severity"] = alert.Severity,
        ["Message"] = alert.Message,
        ["FixHint"] = alert.FixHint,
        ["RepairFlowId"] = alert.RepairFlowId,
        ["RaisedAtUtc"] = alert.RaisedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
    };

    private static async Task WaitForCancelAsync(string probe, CancellationToken ct)
    {
        Mark(probe, "entered");
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            Mark(probe, "cancelled");
            throw;
        }
    }

    private async Task AuditAfterGateAsync(string gate)
    {
        await Task.Run(() => FixtureGates.WaitForFile(gate, FixtureGates.Bound));
        await host.AuditSink.WriteAsync("subscriber.late", "alert");
    }

    private static void Mark(string probe, string line) => FixtureProbe.Write(probe, line);
}
