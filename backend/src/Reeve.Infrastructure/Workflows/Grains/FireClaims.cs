namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class FireClaims(TimeProvider time)
{
    private readonly ExpiringEntries<string, string?> claims = new(time);

    public bool TryClaim(string key, TimeSpan window, string? holder)
    {
        if (string.IsNullOrEmpty(key) || window <= TimeSpan.Zero)
        {
            return true;
        }

        if (claims.TryGet(key, out var held) && (holder is null || !string.Equals(holder, held, StringComparison.Ordinal)))
        {
            return false;
        }

        claims.Set(key, holder, window);
        return true;
    }
}
