using System.Security.Cryptography;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginAssemblyShaHasher
{
    public static async Task<string?> TryComputeAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        try
        {
            return await ComputeAsync(assemblyPath, cancellationToken);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static async Task<string> ComputeAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            assemblyPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }
}
