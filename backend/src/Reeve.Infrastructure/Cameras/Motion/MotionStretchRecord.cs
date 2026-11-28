using System.Globalization;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed record MotionStretchRecord(Guid StretchId, DateTimeOffset Onset, MotionStretchMode Mode)
{
    private const char Separator = '|';

    public string Encode() => string.Create(
        CultureInfo.InvariantCulture,
        $"{StretchId:N}{Separator}{Onset.ToUnixTimeMilliseconds()}{Separator}{(Mode == MotionStretchMode.Counted ? 'c' : 'm')}");

    public static bool TryDecode(string? value, out MotionStretchRecord record)
    {
        record = null!;
        var parts = value?.Split(Separator);
        if (parts is not { Length: 3 }
            || !Guid.TryParseExact(parts[0], "N", out var stretchId)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var onsetMs)
            || parts[2] is not ("c" or "m"))
        {
            return false;
        }

        record = new MotionStretchRecord(
            stretchId,
            DateTimeOffset.FromUnixTimeMilliseconds(onsetMs),
            parts[2] == "c" ? MotionStretchMode.Counted : MotionStretchMode.Masked);
        return true;
    }
}

internal static class MotionKeys
{
    public const string Due = "reeve:cammotion:due";

    public static string Run(Guid cameraId) => $"reeve:cammotion:run:{cameraId:N}";

    public static string Open(Guid cameraId) => $"reeve:cammotion:open:{cameraId:N}";

    public static string Stretch(Guid stretchId) => $"reeve:cammotion:stretch:{stretchId:N}";

    public static string Closing(Guid stretchId) => $"reeve:cammotion:closing:{stretchId:N}";

    public static string Ptz(Guid cameraId) => $"reeve:cammotion:ptz:{cameraId:N}";

    public static string DueMember(Guid cameraId, Guid stretchId) => $"{cameraId:N}|{stretchId:N}";

    public static long DueScore(DateTimeOffset expectedEnd) => expectedEnd.ToUnixTimeMilliseconds();

    public static bool TryParseDueMember(string member, out Guid cameraId, out Guid stretchId)
    {
        cameraId = stretchId = Guid.Empty;
        var parts = member.Split('|');
        return parts is [var camera, var stretch]
            && Guid.TryParseExact(camera, "N", out cameraId)
            && Guid.TryParseExact(stretch, "N", out stretchId);
    }
}
