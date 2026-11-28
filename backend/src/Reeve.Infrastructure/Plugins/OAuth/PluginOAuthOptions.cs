namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class PluginOAuthOptions
{
    public const string SectionName = "Plugins:OAuth";

    public string[] AllowNonPkcePluginTypes { get; set; } = [];

    public int StateTtlSeconds { get; set; } = 900;

    public int RefreshAheadSeconds { get; set; } = 300;

    public int MaxTransientRefreshFailures { get; set; } = 3;

    public int MinSecondsBetweenRefreshAttempts { get; set; } = 60;

    public string? PublicBaseUrl { get; set; }
}
