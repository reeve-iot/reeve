using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Cameras;

public enum CameraStillWithholding
{
    PrivacyShutterClosed,
    LivestreamPrivacyOn,
}

public static class CameraStillPrivacy
{
    public static CameraStillWithholding? WithheldBy(CanonicalDeviceState? state) => state?.Device switch
    {
        CameraDevice { PrivacyShutter: true } => CameraStillWithholding.PrivacyShutterClosed,
        CameraDevice { LivestreamPrivacy: true } => CameraStillWithholding.LivestreamPrivacyOn,
        _ => null,
    };
}
