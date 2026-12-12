using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class TrustedKeysRevalidationJob(
    IServiceScopeFactory scopeFactory,
    ITrustedKeysSource source,
    ITrustedKeysRevalidationLedger ledger,
    ITrustedKeysRevalidationSignal signal,
    TimeProvider time,
    ILogger<TrustedKeysRevalidationJob> logger) : IOwnedJob
{
    public const string Key = "trusted-keys-revalidation";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var peers = signal.ListenForPeers();
        var failures = 0;
        string? failedDigest = null;
        var retryAt = DateTimeOffset.MinValue;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var read = false;
                try
                {
                    var config = await source.ReadAsync(stop).ConfigureAwait(false);
                    read = true;
                    var digest = ManagedTrustedKeys.Digest(config);
                    if (DigestChangedSinceFailure(failedDigest, digest))
                    {
                        failures = 0;
                        failedDigest = null;
                    }

                    if (failedDigest is null || time.GetUtcNow() >= retryAt)
                    {
                        failedDigest = digest;
                        await PassAsync(context, config, stop).ConfigureAwait(false);
                        failures = 0;
                        failedDigest = null;
                    }
                }
                catch (OwnershipLostException) { return; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception exception) when (!read)
                {
                    logger.LogWarning(
                        exception,
                        "Reading the trusted signing keys failed; the read is retried in {Delay}.",
                        Interval);
                }
                catch (Exception exception)
                {
                    failures++;
                    var delay = DelayAfter(failures);
                    retryAt = time.GetUtcNow() + delay;
                    logger.LogWarning(
                        exception,
                        "Revalidating the installed signatures after a change of the trusted signing keys failed; the same list is retried in {Delay}, a changed list at once.",
                        delay);
                }

                await signal.WaitAsync(Interval, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private static bool DigestChangedSinceFailure(string? failedDigest, string digest) =>
        failedDigest is not null && !string.Equals(digest, failedDigest, StringComparison.Ordinal);

    internal static TimeSpan DelayAfter(int failures) =>
        failures <= 0
            ? Interval
            : TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, Interval.Ticks << Math.Min(failures - 1, 8)));

    internal async Task<bool> RunOnceAsync(OwnedContext owner, CancellationToken cancellationToken) =>
        await PassAsync(owner, await source.ReadAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    private async Task<bool> PassAsync(OwnedContext owner, TrustedKeysConfig config, CancellationToken cancellationToken)
    {
        if (await ledger.HoldsAsync(config, cancellationToken).ConfigureAwait(false)) return false;

        owner.EnsureOwner();
        await using var scope = scopeFactory.CreateAsyncScope();
        var revalidated = await scope.ServiceProvider.GetRequiredService<IInstalledSignatureRevalidator>()
            .RevalidateAsync(config, cancellationToken).ConfigureAwait(false);
        owner.EnsureOwner();
        await ledger.RecordAsync(config, cancellationToken).ConfigureAwait(false);
        LogTrustedKeysRevalidated(logger, revalidated);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The trusted signing keys changed; the signatures of {Revalidated} installed plugin instances were revalidated.")]
    private static partial void LogTrustedKeysRevalidated(ILogger logger, int revalidated);
}
