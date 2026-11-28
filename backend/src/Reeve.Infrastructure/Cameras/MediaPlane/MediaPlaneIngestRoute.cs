using System.Buffers.Text;
using System.Text;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public static class MediaPlaneIngestRoute
{
    public const string Prefix = "api/camera-plane/ingest";

    public static string For(Guid pluginInstanceId, string deviceSourceId) =>
        $"{Prefix}/{pluginInstanceId:N}/{Reference(deviceSourceId)}";

    public static string SessionFor(Guid pluginInstanceId, string deviceSourceId, Guid handle) =>
        $"{For(pluginInstanceId, deviceSourceId)}/session/{handle:N}";

    public static string Reference(string deviceSourceId) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(deviceSourceId));

    public static bool TryReadReference(string reference, out string deviceSourceId)
    {
        deviceSourceId = string.Empty;
        if (string.IsNullOrEmpty(reference))
        {
            return false;
        }

        try
        {
            deviceSourceId = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(reference));
            return deviceSourceId.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
