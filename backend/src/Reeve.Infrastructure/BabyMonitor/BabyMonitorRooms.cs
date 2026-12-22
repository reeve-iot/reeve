using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.BabyMonitor;

internal sealed class BabyMonitorRooms(
    IBabyMonitorProfileSource profiles,
    IBabyMonitorCameraReader cameras,
    ICameraMotionReader motion,
    IBabyMonitorPictureProbe pictures,
    IBabyMonitorMessageSender sender,
    IOptions<BabyMonitorOptions> options,
    TimeProvider time,
    DateTimeOffset processStartedAt,
    ILogger<BabyMonitorRoom> logger)
{
    public IBabyMonitorProfileSource Profiles => profiles;

    public IBabyMonitorCameraReader Cameras => cameras;

    public ICameraMotionReader Motion => motion;

    public IBabyMonitorPictureProbe Pictures => pictures;

    public BabyMonitorOptions Options => options.Value;

    public TimeProvider Time => time;

    public DateTimeOffset ProcessStartedAt => processStartedAt;

    public ILogger Logger => logger;

    public async Task<BabyMonitorRoom> OpenAsync(Guid profileId, BabyMonitorSavedRoom? saved, IBabyMonitorRoomStore store, CancellationToken cancellationToken)
    {
        var profile = await profiles.LoadAsync(profileId, cancellationToken);
        return new BabyMonitorRoom(profile, saved, this, new BabyMonitorDelivery(profileId, sender, store, time, logger));
    }
}
