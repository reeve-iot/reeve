using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed partial class PluginUpkeepSignatures(
    IServiceScopeFactory scopes,
    ITrustedKeysSource source,
    ITrustedKeysRevalidationLedger ledger,
    TimeProvider time,
    ILogger<PluginUpkeepSignatures> logger)
{
    public static readonly TimeSpan RetryUnopenedAfter = TimeSpan.FromMinutes(15);

    private (string Keys, DateTimeOffset RetryAt)? incomplete;

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        var trusted = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
        var keys = ManagedTrustedKeys.Digest(trusted);
        if ((incomplete is { } last && last.Keys == keys && time.GetUtcNow() < last.RetryAt)
            || await ledger.HoldsAsync(trusted, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var revalidated = await scope.ServiceProvider.GetRequiredService<IInstalledSignatureRevalidator>()
            .RevalidateAsync(trusted, cancellationToken).ConfigureAwait(false);
        LogRevalidated(logger, revalidated.Changed);
        if (revalidated.Unopened > 0)
        {
            incomplete = (keys, time.GetUtcNow() + RetryUnopenedAfter);
            LogIncomplete(logger, revalidated.Unopened, RetryUnopenedAfter);
            return;
        }

        incomplete = null;
        await ledger.RecordAsync(trusted, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The trusted signing keys changed: the installed plugins were checked again and the signature verdict of {Changed} changed.")]
    private static partial void LogRevalidated(ILogger logger, int changed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Unopened} installed plugins could not be opened to check their signature against the changed trusted keys; they are checked again in {Delay}.")]
    private static partial void LogIncomplete(ILogger logger, int unopened, TimeSpan delay);
}
