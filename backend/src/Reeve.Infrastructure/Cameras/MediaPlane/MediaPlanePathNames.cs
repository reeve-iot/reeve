using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public static class MediaPlanePathNames
{
    public const string Prefix = "reeve-";

    public static string For(Guid pluginInstanceId, string deviceSourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceSourceId);

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{pluginInstanceId:N}\u001F{deviceSourceId}"));
        return $"{Prefix}{pluginInstanceId:N}-{Convert.ToHexStringLower(digest.AsSpan(0, 8))}";
    }
}
