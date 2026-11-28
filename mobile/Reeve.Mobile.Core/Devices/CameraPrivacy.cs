using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public enum CameraPrivacy
{
    None,
    ShutterClosed,
    LivestreamPrivate,
}

public static class CameraPrivacyRule
{
    public const string ShutterKey = "camera.privacyShutter";
    public const string LivestreamKey = "camera.livestreamPrivacy";
    public const string ShutterNotice = "The privacy shutter is closed.";
    public const string LivestreamNotice = "Livestream privacy is on.";

    public static CameraPrivacy Of(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state)
    {
        if (IsOn(state, LivestreamKey))
        {
            return CameraPrivacy.LivestreamPrivate;
        }

        return IsOn(state, ShutterKey) ? CameraPrivacy.ShutterClosed : CameraPrivacy.None;
    }

    public static bool HidesStill(CameraPrivacy privacy) => privacy != CameraPrivacy.None;

    public static string? Notice(CameraPrivacy privacy) => privacy switch
    {
        CameraPrivacy.LivestreamPrivate => LivestreamNotice,
        CameraPrivacy.ShutterClosed => ShutterNotice,
        _ => null,
    };

    private static bool IsOn(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key)
        => state is not null
            && state.TryGetValue(key, out var value)
            && value is { Kind: CapabilityKind.Toggle, Toggle: true };
}
