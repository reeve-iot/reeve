using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Automations.Triggers;

public static class CooldownKey
{
    public static string ForCameraDetection(Guid triggerId, Guid deviceId, string? objectClass, string? zone)
    {
        var subject = string.Join('|',
            deviceId.ToString("N"),
            Normalise(objectClass),
            Normalise(zone));

        return $"{triggerId:N}|sha:{Sha256Hex(subject)[..32]}";
    }

    public static string ForCameraSound(Guid triggerId, Guid deviceId, string? soundClass)
    {
        var subject = string.Join('|', "sound", deviceId.ToString("N"), Normalise(soundClass));

        return $"{triggerId:N}|sha:{Sha256Hex(subject)[..32]}";
    }

    public static string ForCameraMotionStretch(Guid triggerId, Guid deviceId, string? stretchId, string edge)
    {
        var subject = string.Join('|', "motion-stretch", deviceId.ToString("N"), Normalise(stretchId), Normalise(edge));

        return $"{triggerId:N}|sha:{Sha256Hex(subject)[..32]}";
    }

    public static string ForCameraMotionCooldown(Guid triggerId, Guid deviceId)
    {
        var subject = string.Join('|', "motion-cooldown", deviceId.ToString("N"));

        return $"{triggerId:N}|sha:{Sha256Hex(subject)[..32]}";
    }

    public static string TriggerScope(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "-";
        }

        var separator = key.IndexOf('|');
        return separator <= 0 ? key : key[..separator];
    }

    private static string Normalise(string? value)
        => value is null ? string.Empty : value.Trim().ToLower(CultureInfo.InvariantCulture);

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
