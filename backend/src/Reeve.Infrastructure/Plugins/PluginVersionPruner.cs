using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginVersionPruner
{
    Task PruneAsync(Guid repositoryId, string pluginTypeId, string target, string? replaced, CancellationToken cancellationToken);
}

internal sealed partial class PluginVersionPruner(
    IServiceScopeFactory scopes,
    IPluginInstallationRecords records,
    IOptions<PluginsOptions> options,
    IPluginInstallGate installGate,
    PluginDirectoriesInUse directoriesInUse,
    ILogger<PluginVersionPruner> logger,
    InstalledPluginManifestCache? manifestCache = null) : IPluginVersionPruner
{
    private static readonly TimeSpan WriterWait = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan WriterPollInterval = TimeSpan.FromMilliseconds(250);

    public async Task PruneAsync(
        Guid repositoryId, string pluginTypeId, string target, string? replaced, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(replaced) || string.Equals(target, replaced, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await PruneCoreAsync(repositoryId, pluginTypeId, target, replaced, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex,
                "Plugin retention: pruning superseded versions of '{PluginTypeId}' after {Target} failed; nothing further was deleted.",
                pluginTypeId, target);
        }
    }

    private async Task PruneCoreAsync(
        Guid repositoryId, string pluginTypeId, string target, string replaced, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var installRoot = Path.GetFullPath(PluginRepositoryService.ResolveInstallRoot(settings));

        using var gate = await WaitForWritersAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        if (gate is null)
        {
            logger.LogWarning(
                "Plugin retention: an install of '{PluginTypeId}' in this process still runs after {Budget}; superseded versions of {Target} stay.",
                pluginTypeId, WriterWait, target);
            return;
        }

        var rows = await records.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var record = PluginInstallationPrecedence.Pick(rows, pluginTypeId);
        if (record is null
            || record.RepositoryId != repositoryId
            || !string.Equals(record.InstalledVersion?.Trim(), target.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        await using (var scope = scopes.CreateAsyncScope())
        {
            var open = await scope.ServiceProvider.GetRequiredService<IActivePluginUpdates>()
                .ForTypeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
            if (open is not null && !string.Equals(open.ToVersion.Trim(), target.Trim(), StringComparison.Ordinal))
            {
                LogRetentionDeferredForOpenUpdate(logger, pluginTypeId, open.ToVersion, target);
                return;
            }
        }

        var superseded = FindSuperseded(installRoot, record.RepositoryId, pluginTypeId, target.Trim(), replaced.Trim());
        if (superseded.Count == 0)
        {
            return;
        }

        var deleted = DeleteDirectories(
            superseded, directoriesInUse.Snapshot(),
            onDeleted: directory => LogPluginRetentionDeletedSupersededDirectory(logger, directory, pluginTypeId, target, replaced),
            onKept: (directory, why) => LogPluginRetentionKeptDirectory(logger, directory, pluginTypeId, why));
        if (deleted > 0)
        {
            manifestCache?.Invalidate();
        }
    }

    private async Task<IDisposable?> WaitForWritersAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (await installGate.TryEnterSweepAsync(pluginTypeId, cancellationToken).ConfigureAwait(false) is { } lease)
            {
                return lease;
            }

            if (elapsed.Elapsed >= WriterWait)
            {
                return null;
            }

            await Task.Delay(WriterPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<(string Version, string Directory)> FindSuperseded(
        string installRoot, Guid repositoryId, string pluginTypeId, string target, string replaced)
    {
        var repositoryDirectory = Path.Combine(Path.GetFullPath(installRoot), repositoryId.ToString("D"));
        if (!Directory.Exists(repositoryDirectory))
        {
            return [];
        }

        var ofType = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var directory in Directory.GetDirectories(repositoryDirectory))
        {
            if (InstalledPluginManifest.TryRead(directory) is { } manifest
                && string.Equals(manifest.PluginTypeId.Trim(), pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                ofType[Path.GetFileName(directory)] = directory;
            }
        }

        return ofType.ContainsKey(target)
            ? [.. PluginVersionRetention.Decide(ofType.Keys, target, replaced).Delete.Select(v => (v, Path.GetFullPath(ofType[v])))]
            : [];
    }

    internal static bool IsInUse(string versionDirectory, IReadOnlySet<string> loadedDirectories)
    {
        var directory = Path.TrimEndingDirectorySeparator(versionDirectory);
        return loadedDirectories.Any(loaded =>
            loaded.Equals(directory, StringComparison.Ordinal)
            || loaded.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    internal static int DeleteDirectories(
        IReadOnlyList<(string Version, string Directory)> superseded,
        IReadOnlySet<string> loadedDirectories,
        Action<string> onDeleted,
        Action<string, string> onKept)
    {
        var deleted = 0;
        foreach (var (_, directory) in superseded)
        {
            if (IsInUse(directory, loadedDirectories))
            {
                onKept(directory, "a running plugin, an open scope or a registered type still uses it");
                continue;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
                deleted++;
                onDeleted(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onKept(directory, $"it could not be deleted ({ex.Message})");
            }
        }

        return deleted;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin retention: '{PluginTypeId}' has an update to {Open} in flight; superseded versions of {Target} stay.")]
    private static partial void LogRetentionDeferredForOpenUpdate(ILogger logger, string pluginTypeId, string open, string target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin retention: deleted superseded version directory '{Directory}' of '{PluginTypeId}' (kept {Target} and {Replaced}).")]
    private static partial void LogPluginRetentionDeletedSupersededDirectory(ILogger logger, string directory, string pluginTypeId, string target, string replaced);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin retention: kept '{Directory}' of '{PluginTypeId}': {Why}.")]
    private static partial void LogPluginRetentionKeptDirectory(ILogger logger, string directory, string pluginTypeId, string why);
}
