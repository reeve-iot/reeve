namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class PluginOAuthOptions
{
    public const string SectionName = "Plugins:OAuth";

    public string[] AllowNonPkcePluginTypes { get; set; } = [];

    public int StateTtlSeconds { get; set; } = 900;

    public int RefreshAheadSeconds { get; set; } = 300;

    public string? PublicBaseUrl { get; set; }

    internal bool IsFresh(DateTimeOffset expiresAt, TimeProvider time) =>
        expiresAt - time.GetUtcNow() > TimeSpan.FromSeconds(RefreshAheadSeconds);
}
