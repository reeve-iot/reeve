using System.Collections.Frozen;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.Automations.Triggers;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed record BabyMonitorProfileSnapshot(Guid Id, string Name, Guid? CameraDeviceId, IReadOnlyDictionary<Guid, string> Members, BabyMonitorRules Rules);

public sealed class BabyMonitorHousehold
{
    private readonly FrozenDictionary<Guid, BabyMonitorProfileSnapshot> profiles;
    private readonly FrozenDictionary<Guid, Listener[]> listeners;

    public BabyMonitorHousehold(IReadOnlyCollection<BabyMonitorProfileSnapshot> profiles)
    {
        this.profiles = profiles.ToFrozenDictionary(profile => profile.Id);
        listeners = profiles
            .Where(profile => profile.CameraDeviceId is not null)
            .Select(profile => (Camera: profile.CameraDeviceId!.Value, Listener: new Listener(profile.Id, ClassesOf(profile))))
            .Where(pair => pair.Listener.SoundClasses.Count > 0)
            .GroupBy(pair => pair.Camera, pair => pair.Listener)
            .ToFrozenDictionary(camera => camera.Key, camera => camera.ToArray());
    }

    public BabyMonitorProfileSnapshot? Find(Guid profileId) => profiles.GetValueOrDefault(profileId);

    public IReadOnlyList<Guid> ProfilesFor(Guid cameraId, string soundClass) =>
        [.. ListenersOf(cameraId).Where(listener => listener.SoundClasses.Contains(soundClass)).Select(listener => listener.ProfileId)];

    public IReadOnlyList<Guid> ProfilesListeningTo(Guid cameraId) => [.. ListenersOf(cameraId).Select(listener => listener.ProfileId)];

    private static HashSet<string> ClassesOf(BabyMonitorProfileSnapshot profile) =>
        profile.Rules.SoundClasses.Select(SoundClassList.Normalise).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    private Listener[] ListenersOf(Guid cameraId) => listeners.GetValueOrDefault(cameraId) ?? [];

    private sealed record Listener(Guid ProfileId, HashSet<string> SoundClasses);
}
