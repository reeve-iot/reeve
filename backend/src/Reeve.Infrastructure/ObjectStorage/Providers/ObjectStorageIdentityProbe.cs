using System.Text;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

internal static class ObjectStorageIdentityProbe
{
    public const string ProbeNamespace = "storage-identity-probe";

    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("identity-probe");

    public static bool IsProbeable(ObjectStorageProviderDefinition first, ObjectStorageProviderDefinition second) =>
        first.Kind != ObjectStorageProviderKind.Database && second.Kind != ObjectStorageProviderKind.Database;

    public static async Task<bool> SharesStorageAsync(
        IObjectStorageBackend writer, IObjectStorageBackend reader, CancellationToken ct)
    {
        var key = "probe-" + Guid.NewGuid().ToString("N");
        await using (var data = new MemoryStream(Payload, writable: false))
        {
            await writer.WriteAsync(ProbeNamespace, key, data, Payload.Length, sensitive: false, ct).ConfigureAwait(false);
        }

        try
        {
            await using var seen = await reader.OpenReadAsync(ProbeNamespace, key, ct).ConfigureAwait(false);
            return seen is not null;
        }
        finally
        {
            await writer.DeleteAsync(ProbeNamespace, key, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
