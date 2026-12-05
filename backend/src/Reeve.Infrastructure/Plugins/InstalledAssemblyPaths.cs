using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public abstract record PluginAssemblyPathSelection
{
    private PluginAssemblyPathSelection() { }
    public sealed record Resolved(string Path, string? Pin, bool PinReadFailed) : PluginAssemblyPathSelection;
    public sealed record Refused(
        Reeve.Application.Versioning.PluginEntry.Refused Reason, string? Pin) : PluginAssemblyPathSelection;
    public sealed record Missing(bool PinReadFailed) : PluginAssemblyPathSelection;
}

public interface IPluginAssemblyPaths
{
    PluginAssemblyPathSelection Resolve(string pluginTypeId);

    (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId);
}

internal sealed class InstalledAssemblyPaths(
    IOptions<PluginsOptions> pluginsOptions,
    IServiceScopeFactory serviceScopeFactory,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    ILogger<InstalledAssemblyPaths> logger) : IPluginAssemblyPaths
{
    private readonly IReadOnlyList<string> pluginRoots = ResolveRoots(pluginsOptions.Value);

    public PluginAssemblyPathSelection Resolve(string pluginTypeId)
    {
        var (installation, readFailed) = ReadInstallation(pluginTypeId);
        var pinned = installation?.InstalledVersion;
        var selection = PluginInstanceManager.ResolveInstalledAssemblyPath(
            pluginRoots, pluginTypeId, pinned, logger, hostRuntime, installation?.RepositoryId);
        var pin = string.IsNullOrWhiteSpace(pinned) ? null : pinned;
        return selection switch
        {
            PluginInstalledAssemblyResolution.Refused refused => new PluginAssemblyPathSelection.Refused(refused.Reason, pin),
            PluginInstalledAssemblyResolution.Found found => new PluginAssemblyPathSelection.Resolved(found.Path, pin, readFailed),
            _ => new PluginAssemblyPathSelection.Missing(readFailed)
        };
    }

    public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId)
    {
        var (installation, readFailed) = ReadInstallation(pluginTypeId);
        return (installation?.InstalledVersion, readFailed);
    }

    private (Reeve.Domain.Entities.PluginInstallation? Installation, bool ReadFailed) ReadInstallation(string pluginTypeId)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var installations = db.PluginInstallations.AsNoTracking().ToList();

            return (Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(installations, pluginTypeId), false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Part 1: could not resolve DB-pinned installed version for '{PluginTypeId}'; "
                + "falling back to newest-dir resolution.",
                pluginTypeId);
            return (null, true);
        }
    }

    private static IReadOnlyList<string> ResolveRoots(PluginsOptions options)
    {
        string Resolve(string dir) => Path.IsPathRooted(dir)
            ? dir
            : Path.Combine(AppContext.BaseDirectory, dir);

        var bundled = string.IsNullOrWhiteSpace(options.PluginsDirectory) ? "plugins" : options.PluginsDirectory;
        var roots = new List<string> { Resolve(bundled) };
        if (!string.IsNullOrWhiteSpace(options.CustomPluginsDirectory))
            roots.Add(Resolve(options.CustomPluginsDirectory!));
        return roots;
    }
}
