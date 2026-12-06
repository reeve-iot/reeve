using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public readonly record struct MediaPlaneSweepOutcome(int Removed, bool Pending);

public interface IMediaPlanePathSweep
{
    Task<MediaPlaneSweepOutcome> SweepAsync(CancellationToken cancellationToken);
}

public sealed partial class MediaPlanePathReconciler(
    MediaMtxControlClient control,
    ReeveDbContext dbContext,
    MediaPlaneSwitches switches,
    IOptions<CameraMediaPlaneOptions> options,
    ILogger<MediaPlanePathReconciler> logger) : IMediaPlanePathSweep
{
    public async Task<MediaPlaneSweepOutcome> SweepAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.IsConfigured)
        {
            return default;
        }

        var registered = await control.RegisteredPathsAsync(cancellationToken).ConfigureAwait(false);
        var ours = registered
            .Where(path => path.Name.StartsWith(MediaPlanePathNames.Prefix, StringComparison.Ordinal))
            .ToList();
        if (ours.Count == 0)
        {
            return default;
        }

        var expected = await ExpectedPathsAsync(cancellationToken).ConfigureAwait(false);

        var removed = 0;
        var kept = new List<MediaMtxRegisteredPath>();
        foreach (var path in ours)
        {
            if (expected.Contains(path.Name))
            {
                kept.Add(path);
            }
            else if (await control.RemovePathAsync(path.Name, cancellationToken).ConfigureAwait(false))
            {
                removed++;
            }
        }

        if (removed > 0)
        {
            LogOrphanPathsDropped(logger, removed);
        }

        return new MediaPlaneSweepOutcome(
            removed, await ReconcileHoldsAsync(kept, cancellationToken).ConfigureAwait(false));
    }

    private async Task<bool> ReconcileHoldsAsync(
        IReadOnlyList<MediaMtxRegisteredPath> kept, CancellationToken cancellationToken)
    {
        var effective = await switches.CurrentAsync(cancellationToken).ConfigureAwait(false);
        var hold = effective.WebRtc || effective.Fmp4;
        var drifted = kept
            .Where(path => MediaPlaneCameraPaths.IsPullScheme(path.SourceScheme) && path.HeldOpen != hold)
            .ToList();

        var patched = 0;
        var waiting = 0;
        foreach (var path in drifted)
        {
            if (await control.ReaderCountAsync(path.Name, cancellationToken).ConfigureAwait(false) != 0)
            {
                waiting++;
            }
            else if (await control.PatchHoldAsync(path.Name, hold, cancellationToken).ConfigureAwait(false))
            {
                patched++;
            }
        }

        if (patched > 0)
        {
            LogHoldSwitchApplied(logger, patched, hold ? "held open" : "released to their cameras");
        }

        if (waiting > 0)
        {
            LogHoldWaitingForReaders(logger, waiting);
        }

        return waiting > 0;
    }

    private async Task<HashSet<string>> ExpectedPathsAsync(CancellationToken cancellationToken)
    {
        var sources = await dbContext.DeviceSources
            .AsNoTracking()
            .Select(source => new { source.PluginInstanceId, source.ExternalId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return sources
            .Where(source => !string.IsNullOrWhiteSpace(source.ExternalId))
            .Select(source => MediaPlanePathNames.For(source.PluginInstanceId, source.ExternalId))
            .ToHashSet(StringComparer.Ordinal);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped {Count} media-plane paths whose cameras no longer exist.")]
    private static partial void LogOrphanPathsDropped(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} media-plane paths were {State}; the rung's switches asked for it.")]
    private static partial void LogHoldSwitchApplied(ILogger logger, int count, string state);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} media-plane paths still have readers; their hold is left until those leave.")]
    private static partial void LogHoldWaitingForReaders(ILogger logger, int count);
}
