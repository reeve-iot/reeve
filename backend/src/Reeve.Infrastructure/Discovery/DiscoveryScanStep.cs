using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery;

public sealed partial class DiscoveryScanStep(
    IEnumerable<IDiscoveryProvider> networkProviders,
    IPluginInstanceManager plugins,
    DiscoveryCandidateWriter writer,
    IAuditWriter auditWriter,
    DomainMetrics metrics,
    ILogger<DiscoveryScanStep> logger) : IMaintenanceStep
{
    public const string Name = "discovery-scan";

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var answers = await Task.WhenAll(networkProviders.Concat(plugins.GetDiscoveryProviders()).Select(provider => AskAsync(provider, stop)))
            .ConfigureAwait(false);
        var seen = await writer.WriteAsync(answers.SelectMany(answer => answer.Candidates), stop).ConfigureAwait(false);

        var failed = answers.Where(answer => answer.Failure is not null).ToList();
        foreach (var (provider, _, failure) in failed)
        {
            await auditWriter.WriteAsync(new AuditEntry(
                ActorUserId: null,
                "discovery.provider.error",
                "discovery",
                Metadata: new { provider, error = failure!.GetType().Name, message = failure.Message }),
                stop).ConfigureAwait(false);
        }

        if (failed.Count > 0 && failed.Count == answers.Length)
        {
            throw new AggregateException(
                $"No discovery provider answered. {string.Join(' ', failed.Select(answer => $"{answer.Provider}: {answer.Failure!.Message}"))}",
                failed.Select(answer => answer.Failure!));
        }

        return new StepOutcome.Done(new DiscoveryScanSummary(seen).ToString());
    }

    private async Task<Answer> AskAsync(IDiscoveryProvider provider, CancellationToken stop)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var candidates = await provider.DiscoverAsync(stop).WaitAsync(stop).ConfigureAwait(false);
            metrics.RecordDiscoveryScanDuration(provider.ProviderType, Stopwatch.GetElapsedTime(started).TotalSeconds);
            return new Answer(provider.ProviderType, candidates, null);
        }
        catch (Exception failure) when (!stop.IsCancellationRequested)
        {
            LogProviderFailed(logger, failure, provider.ProviderType);
            return new Answer(provider.ProviderType, [], failure);
        }
    }

    private sealed record Answer(string Provider, IReadOnlyList<DiscoveredCandidate> Candidates, Exception? Failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "The discovery provider {Provider} failed; the scan keeps what the others found.")]
    private static partial void LogProviderFailed(ILogger logger, Exception failure, string provider);
}
