using System.Security.Cryptography;
using System.Text;

namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolTokenFingerprint
{
    private const int Length = 16;

    public static string OfToken(string rawToken) =>
        OfHash(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))));

    public static string OfHash(string tokenHash) => tokenHash[..Length];
}
