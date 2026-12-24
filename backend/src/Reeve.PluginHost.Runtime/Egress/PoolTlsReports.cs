using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.Egress;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Egress;

internal sealed partial class PoolTlsReports : IAsyncDisposable
{
    public const int Capacity = 64;
    public const int MaxRememberedHosts = 1024;

    public static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(5);

    private readonly Guid instanceId;
    private readonly HostCalls calls;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly Channel<Report> queue = Channel.CreateBounded<Report>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly CancellationTokenSource stopped = new();
    private readonly object gate = new();
    private readonly HashSet<(string Host, int Port)> accepted = [];
    private Task? loop;

    public PoolTlsReports(Guid instanceId, HostCalls calls, TimeProvider timeProvider, ILogger logger)
    {
        this.instanceId = instanceId;
        this.calls = calls;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    public void Rejected(string host, int port, TlsRejection rejection)
    {
        lock (gate)
        {
            accepted.Remove((host, port));
            if (queue.Writer.TryWrite(new Report(host, port, rejection)))
            {
                loop ??= InstanceLoops.Run(RunAsync);
            }
        }
    }

    public void Accepted(string host, int port)
    {
        lock (gate)
        {
            var key = (host, port);
            if (accepted.Contains(key) || accepted.Count >= MaxRememberedHosts)
            {
                return;
            }

            if (queue.Writer.TryWrite(new Report(host, port, null)))
            {
                accepted.Add(key);
                loop ??= InstanceLoops.Run(RunAsync);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (gate)
        {
            queue.Writer.TryComplete();
            running = loop;
        }

        if (running is null)
        {
            stopped.Dispose();
            return;
        }

        try
        {
            await running.WaitAsync(DrainBudget, timeProvider, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await stopped.CancelAsync().ConfigureAwait(false);
            try
            {
                await running.WaitAsync(DrainBudget, timeProvider, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        if (running.IsCompleted)
        {
            stopped.Dispose();
        }
    }

    private static string CleanRequired(string text, int limit)
    {
        var length = text.Length;
        if (length > limit)
        {
            length = limit;
            if (char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]))
            {
                length--;
            }
        }

        var cleaned = new StringBuilder(length);
        var index = 0;
        while (index < length)
        {
            var character = text[index];
            if (char.IsHighSurrogate(character) && index + 1 < length && char.IsLowSurrogate(text[index + 1]))
            {
                cleaned.Append(character).Append(text[index + 1]);
                index += 2;
            }
            else
            {
                cleaned.Append(char.IsControl(character) || char.IsSurrogate(character) ? '?' : character);
                index++;
            }
        }

        return cleaned.ToString();
    }

    private static string? Clean(string? text, int limit) => text is null ? null : CleanRequired(text, limit);

    private async Task RunAsync()
    {
        await foreach (var report in queue.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                await SendAsync(report).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (report.Rejection is null)
                {
                    lock (gate)
                    {
                        accepted.Remove((report.Host, report.Port));
                    }
                }

                if (logger.IsEnabled(LogLevel.Debug))
                {
                    var error = exception.GetType().Name;
                    LogDropped(logger, error);
                }
            }
        }
    }

    private Task<PoolEmpty> SendAsync(Report report)
    {
        if (report.Rejection is not { } rejection)
        {
            return calls.CallAsync(
                EgressTargets.TlsAccepted,
                new TlsAcceptedRequest(instanceId, report.Host, report.Port),
                PoolEgressJson.Default.TlsAcceptedRequest,
                PoolProtocolJson.Default.PoolEmpty,
                stopped.Token);
        }

        return calls.CallAsync(
            EgressTargets.TlsRejected,
            new TlsRejectedRequest(
                instanceId,
                report.Host,
                report.Port,
                CleanRequired(rejection.Issuer, TlsReportLimits.CertificateTextLength),
                (int)rejection.PolicyErrors,
                rejection.ChainStatus.Take(TlsReportLimits.ChainStatusCount).Select(status => CleanRequired(status, TlsReportLimits.ChainStatusLength)).ToList(),
                Clean(rejection.Subject, TlsReportLimits.CertificateTextLength),
                rejection.NotBefore,
                rejection.NotAfter,
                Clean(rejection.ThumbprintSha256, TlsReportLimits.ThumbprintLength)),
            PoolEgressJson.Default.TlsRejectedRequest,
            PoolProtocolJson.Default.PoolEmpty,
            stopped.Token);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A report about a certificate was dropped ({Error}).")]
    private static partial void LogDropped(ILogger logger, string error);

    private sealed record Report(string Host, int Port, TlsRejection? Rejection);
}
