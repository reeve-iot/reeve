using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneIngestCredential
{
    private readonly byte[] secret;

    public MediaPlaneIngestCredential(string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        this.secret = Encoding.UTF8.GetBytes(secret);
    }

    public static MediaPlaneIngestCredential? For(CameraMediaPlaneOptions options) =>
        options.ServesIngest ? new MediaPlaneIngestCredential(options.IngestSecret!) : null;

    public string PasswordFor(string path) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(path)).AsSpan(0, 16));

    public bool Matches(string path, string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
                   Encoding.UTF8.GetBytes(username), Encoding.UTF8.GetBytes(path))
               && CryptographicOperations.FixedTimeEquals(
                   Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(PasswordFor(path)));
    }
}
