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

internal sealed class PluginVersionPruner(
    IServiceScopeFactory scopes,
    IPluginInstallationRecords records,
    IOptions<PluginsOptions> options,
    IPluginInstallGate installGate,
    ILogger<PluginVersionPruner> logger,
    InstalledPluginManifestCache? manifestCache = null,
    Func<IReadOnlySet<string>>? loadedDirectories = null) : IPluginVersionPruner
{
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
        var budget = PluginRetentionHold.BudgetOf(settings);

        using var gate = await WaitForWritersAsync(pluginTypeId, budget, cancellationToken).ConfigureAwait(false);
        if (gate is null)
        {
            logger.LogWarning(
                "Plugin retention: an install of '{PluginTypeId}' in this process still runs after {Budget}; superseded versions of {Target} stay.",
                pluginTypeId, budget, target);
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
                logger.LogInformation(
                    "Plugin retention: '{PluginTypeId}' has an update to {Open} in flight; superseded versions of {Target} stay.",
                    pluginTypeId, open.ToVersion, target);
                return;
            }
        }

        var superseded = FindSuperseded(installRoot, record.RepositoryId, pluginTypeId, target.Trim(), replaced.Trim());
        if (superseded.Count == 0)
        {
            return;
        }

        var deleted = DeleteDirectories(
            superseded, (loadedDirectories ?? PluginLoadContext.LoadedDirectories)(),
            onDeleted: directory => logger.LogInformation(
                "Plugin retention: deleted superseded version directory '{Directory}' of '{PluginTypeId}' (kept {Target} and {Replaced}).",
                directory, pluginTypeId, target, replaced),
            onKept: (directory, why) => logger.LogInformation(
                "Plugin retention: kept '{Directory}' of '{PluginTypeId}': {Why}.", directory, pluginTypeId, why));
        if (deleted > 0)
        {
            manifestCache?.Invalidate();
        }
    }

    private async Task<IDisposable?> WaitForWritersAsync(string pluginTypeId, TimeSpan budget, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (await installGate.TryEnterSweepAsync(pluginTypeId, cancellationToken).ConfigureAwait(false) is { } lease)
            {
                return lease;
            }

            if (elapsed.Elapsed >= budget)
            {
                return null;
            }

            await Task.Delay(PluginRetentionHold.PollInterval, cancellationToken).ConfigureAwait(false);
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
                onKept(directory, "code from it is still loaded in this process");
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
}
