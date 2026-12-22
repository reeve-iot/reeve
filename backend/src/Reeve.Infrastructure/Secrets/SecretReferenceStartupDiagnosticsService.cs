using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed partial class SecretReferenceStartupDiagnosticsService(
    ISecretReferenceReader references,
    ISecretResolver resolver,
    SecretDiagnosticsSnapshot snapshot,
    ILogger<SecretReferenceStartupDiagnosticsService> logger,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider) : BackgroundService
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
            await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    await ReportAsync(stoppingToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Startup secret-reference diagnostics could not complete; the application remains available and the scan is retried.");
                }
                await Task.Delay(RetryDelay, timeProvider, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ReportAsync(CancellationToken cancellationToken)
    {
        var occurrences = await references.GetSecretReferenceOccurrencesAsync(cancellationToken).ConfigureAwait(false);
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, SecretProviderFailureKind>(StringComparer.Ordinal);
        using var concurrency = new SemaphoreSlim(8);
        await Task.WhenAll(occurrences.Select(item => item.Reference).Distinct(StringComparer.Ordinal).Select(async reference =>
        {
            await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { _ = await resolver.ResolveUncachedAsync(reference, cancellationToken).ConfigureAwait(false); }
            catch (SecretProviderException exception) { failures[reference] = exception.Kind; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { failures[reference] = SecretProviderFailureKind.InvalidReference; }
            finally { concurrency.Release(); }
        })).ConfigureAwait(false);

        foreach (var occurrence in occurrences)
        {
            if (!failures.TryGetValue(occurrence.Reference, out var failure)) continue;
            var parsed = TryParse(occurrence.Reference);
            logger.LogWarning(
                "Secret reference is unresolved at startup: provider {ProviderId}, path {Path}, owner type {OwnerType}, owner {Owner}, setting {Setting}, failure {FailureKind}.",
                parsed.ProviderId, parsed.Path, occurrence.OwnerType, occurrence.Owner, occurrence.Path, failure);
        }
        snapshot.RecordScan(occurrences.Count(item => failures.ContainsKey(item.Reference)), timeProvider.GetUtcNow());
        LogUnresolvedReferencesFound(logger, snapshot.UnresolvedReferenceCount);
    }

    private static (string ProviderId, string Path) TryParse(string reference)
    {
        try
        {
            var parsed = SecretReferenceParser.Parse(reference);
            return (parsed.ProviderId, parsed.Path);
        }
        catch (SecretProviderException) { return ("unknown", "unknown"); }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup secret-reference diagnostics found {UnresolvedReferenceCount} unresolved references.")]
    private static partial void LogUnresolvedReferencesFound(ILogger logger, int? unresolvedReferenceCount);
}
