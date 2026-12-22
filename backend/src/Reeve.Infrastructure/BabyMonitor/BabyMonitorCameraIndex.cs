using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed record BabyMonitorCameraTargets(
    IReadOnlyDictionary<Guid, IReadOnlyList<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>> ByCamera)
{
    public IReadOnlyList<Guid> ProfilesFor(Guid cameraId, string soundClass)
        => ByCamera.TryGetValue(cameraId, out var profiles)
            ? profiles.Where(profile => profile.SoundClasses.Contains(soundClass, StringComparer.OrdinalIgnoreCase))
                .Select(profile => profile.ProfileId).ToArray()
            : Array.Empty<Guid>();

    public IReadOnlyList<Guid> ProfilesListeningTo(Guid cameraId)
        => ByCamera.TryGetValue(cameraId, out var profiles) ? profiles.Select(profile => profile.ProfileId).ToArray() : Array.Empty<Guid>();
}

public interface IBabyMonitorCameraIndex
{
    ValueTask<BabyMonitorCameraTargets> GetAsync(CancellationToken ct);
}

public sealed class BabyMonitorCameraIndex(
    IBabyMonitorProfileSource source,
    IOptions<BabyMonitorOptions> options,
    ILogger<BabyMonitorCameraIndex> logger,
    TimeProvider timeProvider) : IBabyMonitorCameraIndex
{
    private sealed record Entry(BabyMonitorCameraTargets Targets, long LoadedAtTimestamp);
    private static readonly BabyMonitorCameraTargets Empty = new(new Dictionary<Guid, IReadOnlyList<(Guid, IReadOnlySet<string>)>>());
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Entry? _entry;

    public async ValueTask<BabyMonitorCameraTargets> GetAsync(CancellationToken ct)
    {
        var current = _entry;
        if (current is not null)
        {
            if (timeProvider.GetElapsedTime(current.LoadedAtTimestamp) < TimeSpan.FromSeconds(options.Value.CameraIndexRefreshSeconds))
            {
                return current.Targets;
            }

            if (!_gate.Wait(0)) return current.Targets;
            try
            {
                current = _entry;
                if (current is not null && timeProvider.GetElapsedTime(current.LoadedAtTimestamp)
                    < TimeSpan.FromSeconds(options.Value.CameraIndexRefreshSeconds)) return current.Targets;
                return await ReloadAsync(current, ct).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            current = _entry;
            return current is null ? await ReloadAsync(null, ct).ConfigureAwait(false) : current.Targets;
        }
        finally { _gate.Release(); }
    }

    public void Invalidate() => _entry = null;

    private async Task<BabyMonitorCameraTargets> ReloadAsync(Entry? previous, CancellationToken ct)
    {
        try
        {
            var household = await source.LoadAsync(ct).ConfigureAwait(false);
            var byCamera = new Dictionary<Guid, List<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>>();
            if (household.Enabled)
            {
                foreach (var profile in household.Profiles)
                {
                    if (profile.CameraDeviceId is not { } cameraId) continue;
                    var classes = profile.Rules.SoundClasses
                        .Select(SoundClassList.Normalise).Where(value => value is not null)
                        .Select(value => value!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (classes.Count == 0) continue;
                    if (!byCamera.TryGetValue(cameraId, out var rows)) byCamera[cameraId] = rows = [];
                    rows.Add((profile.Id, classes));
                }
            }

            var targets = new BabyMonitorCameraTargets(byCamera.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>)pair.Value));
            _entry = new Entry(targets, timeProvider.GetTimestamp());
            return targets;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Baby monitor camera index refresh failed.");
            if (previous is not null)
            {
                _entry = previous with { LoadedAtTimestamp = timeProvider.GetTimestamp() };
                return previous.Targets;
            }
            _entry = new Entry(Empty, timeProvider.GetTimestamp());
            return Empty;
        }
    }
}
