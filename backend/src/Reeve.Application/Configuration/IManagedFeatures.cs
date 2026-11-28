namespace Reeve.Application.Configuration;

public interface IManagedFeatures
{
    IReadOnlyCollection<string> Keys { get; }
}

public sealed record ManagedConfigurationError(string Feature, string Reason, DateTimeOffset AtUtc)
{
    public const string LastValidStaysInForce = "No part of the change is applied; the last valid configuration stays in force.";

    public const string OidcLocalLoginRule = "oidc-local-login";

    public const string FilesRule = "files";

    public static bool KeepsLastValid(string feature) => !string.Equals(feature, OidcLocalLoginRule, StringComparison.Ordinal);
}

public interface IManagedConfigurationErrors
{
    IReadOnlyList<ManagedConfigurationError> Open { get; }

    IReadOnlyList<ManagedConfigurationError> AwaitingRestart { get; }
}
