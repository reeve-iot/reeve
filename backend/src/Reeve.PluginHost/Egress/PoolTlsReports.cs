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
    public const int MaxCertificateTextLength = 1024;
    public const int MaxThumbprintLength = 128;
    public const int MaxChainStatusLength = 64;
    public const int MaxChainStatusCount = 16;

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
    private readonly Task loop;

    public PoolTlsReports(Guid instanceId, HostCalls calls, TimeProvider timeProvider, ILogger logger)
    {
        this.instanceId = instanceId;
        this.calls = calls;
        this.timeProvider = timeProvider;
        this.logger = logger;
        loop = Task.Run(RunAsync);
    }

    public void Rejected(string host, int port, TlsRejection rejection)
    {
        lock (gate)
        {
            accepted.Remove((host, port));
            queue.Writer.TryWrite(new Report(host, port, rejection));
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
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        try
        {
            await loop.WaitAsync(DrainBudget, timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await stopped.CancelAsync().ConfigureAwait(false);
            try
            {
                await loop.WaitAsync(DrainBudget, timeProvider).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        if (loop.IsCompleted)
        {
            stopped.Dispose();
        }
    }

    private static string CleanRequired(string text, int limit)
    {
        var cut = text.Length > limit ? text[..limit] : text;
        return cut.Any(char.IsControl) ? string.Concat(cut.Select(character => char.IsControl(character) ? '?' : character)) : cut;
    }

    private static string? Clean(string? text, int limit) => text is null ? null : CleanRequired(text, limit);

    private async Task RunAsync()
    {
        await foreach (var report in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await SendAsync(report).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogDropped(logger, exception.GetType().Name);
            }
        }
    }

    private Task SendAsync(Report report)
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
                CleanRequired(rejection.Issuer, MaxCertificateTextLength),
                (int)rejection.PolicyErrors,
                rejection.ChainStatus.Take(MaxChainStatusCount).Select(status => CleanRequired(status, MaxChainStatusLength)).ToList(),
                Clean(rejection.Subject, MaxCertificateTextLength),
                rejection.NotBefore,
                rejection.NotAfter,
                Clean(rejection.ThumbprintSha256, MaxThumbprintLength)),
            PoolEgressJson.Default.TlsRejectedRequest,
            PoolProtocolJson.Default.PoolEmpty,
            stopped.Token);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A report about a certificate was dropped ({Error}).")]
    private static partial void LogDropped(ILogger logger, string error);

    private sealed record Report(string Host, int Port, TlsRejection? Rejection);
}
