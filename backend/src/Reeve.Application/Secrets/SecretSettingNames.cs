using Reeve.Application.Configuration;

namespace Reeve.Application.Secrets;

public static class SecretSettingNames
{
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Database:Password", "Redis:Password", "Authentication:Jwt:SigningKey",
        "Authentication:Oidc:StateSigningKey",
        "BootstrapAdmin:InitialPassword", "Metrics:BearerToken", "Plugins:GitHubToken",
        "MatterBridge:WorkloadToken", "Plugins:Pools:Default:Token",
        "Cameras:MediaPlane:Password", "Cameras:MediaPlane:IngestSecret",
        "DataProtection:Kek", "DataProtection:KekPrevious",
        "Cluster:Redis:AskAuthenticationKey", "Cluster:Redis:AskAuthenticationPreviousKey"
    };

    public static IReadOnlyList<ListSecretPattern> ListPatterns { get; } =
        [
            new("Managed:Indexes:Indexes:*:Token", FeatureKeys.Indexes, "Key"),
            new("Managed:Oidc:Providers:*:ClientSecret", FeatureKeys.Oidc, "Id"),
            new("Managed:ObjectStorage:Providers:*:SecretKey", FeatureKeys.ObjectStorage, "Name"),
            new("Managed:Pools:Pools:*:Token", FeatureKeys.PluginPools, "Id"),
        ];

    public static bool MatchesListPattern(string setting) => FindListPattern(setting) is not null;

    public static ListSecretPattern? FindListPattern(string setting)
    {
        var parts = setting.Split(':');
        return ListPatterns.FirstOrDefault(pattern =>
        {
            var template = pattern.Pattern.Split(':');
            return template.Length == parts.Length
                && template.Zip(parts).All(pair => pair.First == "*"
                    ? pair.Second.Length > 0 && pair.Second.All(char.IsAsciiDigit)
                    : string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));
        });
    }

    public static bool IsKnown(string setting) => All.Contains(setting) || MatchesListPattern(setting);
}

public sealed record ListSecretPattern(string Pattern, string Feature, string IdentityProperty)
{
    public string Field => Pattern[(Pattern.LastIndexOf(':') + 1)..];

    public string IdentityPath(string setting) => setting[..(setting.LastIndexOf(':') + 1)] + IdentityProperty;
}
