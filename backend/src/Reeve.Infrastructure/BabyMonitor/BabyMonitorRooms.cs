using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.BabyMonitor;

internal sealed class BabyMonitorRooms(
    IConfigView<BabyMonitorHousehold> households,
    IBabyMonitorCameraReader cameras,
    ICameraMotionReader motion,
    IBabyMonitorPictureProbe pictures,
    IBabyMonitorMessageSender sender,
    IOptions<BabyMonitorOptions> options,
    TimeProvider time,
    DateTimeOffset processStartedAt,
    ILogger<BabyMonitorRoom> logger)
{
    public IBabyMonitorCameraReader Cameras => cameras;

    public ICameraMotionReader Motion => motion;

    public IBabyMonitorPictureProbe Pictures => pictures;

    public BabyMonitorOptions Options => options.Value;

    public TimeProvider Time => time;

    public DateTimeOffset ProcessStartedAt => processStartedAt;

    public ILogger Logger => logger;

    public BabyMonitorProfileSnapshot? Profile(Guid profileId) => households.Current.Find(profileId);

    public BabyMonitorRoom Open(Guid profileId, BabyMonitorSavedRoom? saved, IBabyMonitorRoomStore store) =>
        new(Profile(profileId), saved, this, new BabyMonitorDelivery(profileId, sender, store, time, logger));
}
