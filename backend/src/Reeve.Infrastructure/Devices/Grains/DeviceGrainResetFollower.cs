using Reeve.Api.Contracts.Changes;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed class DeviceGrainResetFollower(Func<ILiveDeviceStates> states) : IWriterChangeFollower
{
    public IReadOnlySet<ChangeKind> Kinds { get; } = new HashSet<ChangeKind> { ChangeKind.LiveDevice };

    public Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct)
    {
        var devices = changes.Select(change => change.Id).OfType<Guid>().Distinct().ToArray();
        return devices.Length == 0 ? Task.CompletedTask : states().ResetAsync(devices);
    }
}
