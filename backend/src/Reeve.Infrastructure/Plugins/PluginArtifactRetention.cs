using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginArtifactRetention
{
    Task ReclaimAsync(
        Guid repositoryId, string pluginTypeId, string target, string? replaced, CancellationToken cancellationToken);
}

internal sealed partial class PluginArtifactRetention(
    IServiceScopeFactory scopes,
    Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider lockProvider,
    IOptions<PluginsOptions> options,
    ILogger<PluginArtifactRetention> logger) : IPluginArtifactRetention
{
    public async Task ReclaimAsync(
        Guid repositoryId, string pluginTypeId, string target, string? replaced, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(replaced) || string.Equals(target, replaced, StringComparison.Ordinal))
        {
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PluginRetentionHold.DetachedReclaimDeadline);
        try
        {
            await ReclaimCoreAsync(repositoryId, pluginTypeId, target.Trim(), replaced.Trim(), deadline.Token)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            LogPluginRetentionHostStoppingStored(logger, pluginTypeId);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex,
                "Plugin retention: reclaiming stored artifacts of superseded versions of '{PluginTypeId}' after {Target} failed.",
                pluginTypeId, target);
        }
    }

    private async Task ReclaimCoreAsync(
        Guid repositoryId, string pluginTypeId, string target, string replaced, CancellationToken cancellationToken)
    {
        var budget = PluginRetentionHold.BudgetOf(options.Value);

        HashSet<string> present;
        await using (var scanScope = scopes.CreateAsyncScope())
        {
            present = await PresentDigestsAsync(
                scanScope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
                scanScope.ServiceProvider.GetRequiredService<IPluginArtifactStore>(),
                repositoryId, pluginTypeId, cancellationToken).ConfigureAwait(false);
        }

        if (present.Count == 0)
        {
            return;
        }

        var (hold, blockedOn) = await PluginRetentionHold.TakeAsync(
            lockProvider, repositoryId, pluginTypeId, budget, logger, cancellationToken).ConfigureAwait(false);
        if (hold is null)
        {
            logger.LogWarning(
                "Plugin retention: {Blocker} of '{PluginTypeId}' still held after {Budget}; its stored artifacts stay.",
                blockedOn, pluginTypeId, budget);
            return;
        }

        await using (hold)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var artifactStore = scope.ServiceProvider.GetRequiredService<IPluginArtifactStore>();

            var record = PluginInstallationPrecedence.Pick(
                await db.PluginInstallations.AsNoTracking().Where(i => i.RepositoryId == repositoryId)
                    .ToListAsync(cancellationToken).ConfigureAwait(false),
                pluginTypeId);
            if (record is null || !string.Equals(record.InstalledVersion?.Trim(), target, StringComparison.Ordinal))
            {
                return;
            }

            var open = await scope.ServiceProvider.GetRequiredService<IActivePluginUpdates>()
                .ForTypeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
            if (open is not null && !string.Equals(open.ToVersion.Trim(), target, StringComparison.Ordinal))
            {
                return;
            }

            var (releases, thisTypeRows) = await ReadReleasesAsync(db, repositoryId, pluginTypeId, cancellationToken).ConfigureAwait(false);
            var otherDigests = await DigestsOfOtherReleasesAsync(db, thisTypeRows, cancellationToken).ConfigureAwait(false);

            var stored = releases.Where(r => present.Contains(r.Digest)).ToList();
            var drop = PluginVersionRetention.Decide(
                stored.Select(s => s.Version).Append(target).Append(replaced), target, replaced).Delete.ToHashSet(StringComparer.Ordinal);
            if (drop.Count == 0)
            {
                return;
            }

            var protectedDigests = releases.Where(r => !drop.Contains(r.Version)).Select(r => r.Digest)
                .Concat(otherDigests)
                .Concat(await DigestsNamedByRecordsAsync(db, cancellationToken).ConfigureAwait(false))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var digest in stored.Where(s => drop.Contains(s.Version)).Select(s => s.Digest).Distinct(StringComparer.Ordinal))
            {
                if (hold.IsLost)
                {
                    LogPluginRetentionLocksWereLost(logger, pluginTypeId);
                    return;
                }

                if (!protectedDigests.Contains(digest))
                {
                    await DeleteAsync(artifactStore, pluginTypeId, digest, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task<HashSet<string>> PresentDigestsAsync(
        ReeveDbContext db, IPluginArtifactStore artifactStore, Guid repositoryId, string pluginTypeId,
        CancellationToken cancellationToken)
    {
        var (releases, _) = await ReadReleasesAsync(db, repositoryId, pluginTypeId, cancellationToken).ConfigureAwait(false);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var digest in releases.Select(r => r.Digest).Distinct(StringComparer.Ordinal))
        {
            if (await artifactStore.GetLastWrittenUtcAsync(digest, cancellationToken).ConfigureAwait(false) is not null)
            {
                present.Add(digest);
            }
        }

        return present;
    }

    internal static async Task<HashSet<string>> DigestsOfOtherReleasesAsync(
        ReeveDbContext db, HashSet<Guid> thisTypeRows, CancellationToken cancellationToken)
    {
        var otherDigests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in await db.PluginRepositoryReleases.AsNoTracking().Select(r => new { r.Id, r.Sha256 })
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!thisTypeRows.Contains(row.Id) && PluginArtifactStore.TryNormalizeDigest(row.Sha256, out var other))
            {
                otherDigests.Add(other);
            }
        }

        return otherDigests;
    }

    internal static async Task<(List<(string Version, string Digest)> Releases, HashSet<Guid> ThisTypeRows)> ReadReleasesAsync(
        ReeveDbContext db, Guid repositoryId, string pluginTypeId, CancellationToken cancellationToken)
    {
        var probe = JsonSerializer.Serialize(new { pluginTypeId });
        var rows = await db.PluginRepositoryReleases.AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && EF.Functions.JsonContains(r.ManifestJson, probe))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var releases = new List<(string Version, string Digest)>();
        var thisTypeRows = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (DeclaresType(row.ManifestJson, pluginTypeId) && PluginArtifactStore.TryNormalizeDigest(row.Sha256, out var digest))
            {
                releases.Add((row.Version.Trim(), digest));
                thisTypeRows.Add(row.Id);
            }
        }

        return (releases, thisTypeRows);
    }

    private async Task DeleteAsync(
        IPluginArtifactStore artifactStore, string pluginTypeId, string digest, CancellationToken cancellationToken)
    {
        try
        {
            if (await artifactStore.DeleteAsync(digest, cancellationToken).ConfigureAwait(false))
            {
                LogPluginRetentionDeletedStoredArtifact(logger, digest, pluginTypeId);
            }
        }
        catch (ObjectStorageMigrationInProgressException)
        {
            LogPluginRetentionObjectStorageMigrating(logger, digest, pluginTypeId);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex,
                "Plugin retention: deleting stored artifact {Digest} of '{PluginTypeId}' failed; the object stays.",
                digest, pluginTypeId);
        }
    }

    private static async Task<List<string>> DigestsNamedByRecordsAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var named = await db.PluginInstallations.AsNoTracking()
            .Where(i => i.ArtifactSha256 != null)
            .Select(i => i.ArtifactSha256!)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var digests = new List<string>(named.Count);
        foreach (var n in named)
        {
            if (PluginArtifactStore.TryNormalizeDigest(n, out var normalized))
            {
                digests.Add(normalized);
            }
        }

        return digests;
    }

    private static bool DeclaresType(string manifestJson, string pluginTypeId)
    {
        try
        {
            using var document = JsonDocument.Parse(manifestJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("pluginTypeId", out var id)
                && id.ValueKind == JsonValueKind.String
                && string.Equals(id.GetString()?.Trim(), pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin retention: the host is stopping; stored artifacts of '{PluginTypeId}' stay.")]
    private static partial void LogPluginRetentionHostStoppingStored(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin retention: the locks of '{PluginTypeId}' were lost; the remaining objects wait for the next pass.")]
    private static partial void LogPluginRetentionLocksWereLost(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin retention: deleted stored artifact {Digest} of a superseded version of '{PluginTypeId}'.")]
    private static partial void LogPluginRetentionDeletedStoredArtifact(ILogger logger, string digest, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin retention: object storage is migrating; stored artifact {Digest} of '{PluginTypeId}' stays.")]
    private static partial void LogPluginRetentionObjectStorageMigrating(ILogger logger, string digest, string pluginTypeId);
}
