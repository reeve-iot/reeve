using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Reeve.Infrastructure.Authentication;

public sealed class OidcSigningKeyRefetchGate(TimeProvider timeProvider)
{
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();
    private readonly Dictionary<string, (DateTimeOffset StartedAt, Task<OpenIdConnectConfiguration> Fetch)> refetches =
        new(StringComparer.Ordinal);

    public Task<OpenIdConnectConfiguration> Refetch(string metadataAddress, Func<Task<OpenIdConnectConfiguration>> fetch)
    {
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            if (refetches.TryGetValue(metadataAddress, out var last) && now - last.StartedAt < Window)
            {
                return last.Fetch;
            }

            var started = Task.Run(fetch);
            refetches[metadataAddress] = (now, started);
            return started;
        }
    }
}
