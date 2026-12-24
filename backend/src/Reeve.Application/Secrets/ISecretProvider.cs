namespace Reeve.Application.Secrets;

public sealed record SecretValue(string Value, string? Version = null);

public enum SecretProviderFailureKind
{
    NotFound,
    Forbidden,
    Unavailable,
    UnknownProvider,
    InvalidReference,
    Destroyed
}

public sealed class SecretProviderException(SecretProviderFailureKind kind, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public SecretProviderFailureKind Kind { get; } = kind;
}

public sealed record SecretReference(string ProviderId, string Path, string Key, string? Version = null);

public static class SecretReferenceParser
{
    public const string ReferencePrefix = "ref:";

    public static bool IsReference(string? value)
        => value?.StartsWith(ReferencePrefix, StringComparison.Ordinal) == true;

    public static SecretReference ParseReference(string value)
    {
        if (!IsReference(value))
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Secret reference must start with 'ref:'.");
        return Parse(value[4..]);
    }

    public static SecretReference Parse(string value)
    {
        var colon = value.IndexOf(':');
        var hash = value.IndexOf('#', colon + 1);
        if (colon <= 0 || hash <= colon + 1 || hash == value.Length - 1 || value.IndexOf('#', hash + 1) >= 0)
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Secret reference must be '<provider-id>:<path>#<key>[@<version>]'.");
        var provider = value[..colon];
        if (provider.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Secret reference provider id is invalid.");
        var path = value[(colon + 1)..hash];
        var keyVersion = value[(hash + 1)..];
        var key = ParseKeyAndVersion(keyVersion, out var version);
        if (key.Length == 0 || key.EndsWith('@'))
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Secret reference key or version is empty.");
        return new SecretReference(provider, path, key, version);
    }

    private static string ParseKeyAndVersion(string keyVersion, out string? version)
    {
        var at = keyVersion.LastIndexOf('@');
        string key;
        version = null;
        if (at >= 0 && at < keyVersion.Length - 1 && keyVersion[(at + 1)..].All(char.IsDigit))
        {
            key = keyVersion[..at];
            version = keyVersion[(at + 1)..];
            if (!int.TryParse(version, out var parsedVersion) || parsedVersion < 1)
                throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Secret reference version must be a positive integer.");
        }
        else
        {
            var suffix = at < 0 ? "" : keyVersion[(at + 1)..];
            if (suffix.StartsWith('v') && suffix.Length > 1 && suffix[1..].All(char.IsDigit))
                throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Secret reference version must be a positive integer.");
            key = keyVersion;
        }
        return key;
    }
}

public sealed record SecretReferenceMergeResult(string? StoredValue, bool PreserveStoredForm);
public sealed record SecretReferenceBindingChange(string Field, string? PreviousReference, string? CurrentReference);

public static class SecretMask
{
    public const string Value = "***";

    public static void RefuseMixed(IEnumerable<KeyValuePair<string, string>> submitted, IReadOnlyCollection<string> secretFields)
    {
        var names = new HashSet<string>(secretFields, StringComparer.OrdinalIgnoreCase);
        foreach (var (field, value) in submitted)
        {
            if (names.Contains(field) && value != Value && value?.Contains(Value, StringComparison.Ordinal) == true)
                throw new ArgumentException(
                    $"The field '{field}' holds '{Value}' together with other text. '{Value}' stands for the saved value, which cannot be extended: enter the whole value again, or leave the field unchanged.");
        }
    }
}

public static class SecretReferenceMerge
{
    public static SecretReferenceMergeResult Merge(string? storedRaw, string? incoming, string? currentReadable = null)
    {
        if (storedRaw is not null && (incoming == SecretMask.Value
            || string.Equals(incoming, storedRaw, StringComparison.Ordinal)
            || currentReadable is not null && string.Equals(incoming, currentReadable, StringComparison.Ordinal)))
            return new SecretReferenceMergeResult(storedRaw, true);
        return incoming == SecretMask.Value
            ? new SecretReferenceMergeResult(null, true)
            : new SecretReferenceMergeResult(incoming, false);
    }

    public static IReadOnlyDictionary<string, string?> WithNullableValues(IReadOnlyDictionary<string, string> source) =>
        (IReadOnlyDictionary<string, string?>)source;

    public static bool HasBindingChanges(
        IReadOnlyDictionary<string, string?> prior,
        IReadOnlyDictionary<string, string?> incoming) => BindingChanges(prior, incoming).Count > 0;

    public static IReadOnlyList<SecretReferenceBindingChange> BindingChanges(
        IReadOnlyDictionary<string, string?> prior,
        IReadOnlyDictionary<string, string?> incoming,
        StringComparer? fieldComparer = null)
    {
        var changes = new List<SecretReferenceBindingChange>();
        foreach (var field in prior.Keys.Union(incoming.Keys, fieldComparer ?? StringComparer.OrdinalIgnoreCase))
        {
            prior.TryGetValue(field, out var previous);
            incoming.TryGetValue(field, out var current);
            if (string.Equals(previous, current, StringComparison.Ordinal)) continue;
            var previousReference = SecretReferenceParser.IsReference(previous) ? previous : null;
            var currentReference = SecretReferenceParser.IsReference(current) ? current : null;
            if (previousReference is not null || currentReference is not null)
                changes.Add(new SecretReferenceBindingChange(field, previousReference, currentReference));
        }
        return changes;
    }

    public static async Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlySet<string> sensitiveFields,
        Func<string, CancellationToken, Task<string>> resolve,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(stored, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in stored)
        {
            if (!SecretReferenceParser.IsReference(pair.Value)) continue;
            if (!sensitiveFields.Contains(pair.Key))
                throw new SecretProviderException(SecretProviderFailureKind.InvalidReference,
                    $"Secret reference '{pair.Value}' for field '{pair.Key}' is not allowed because the field is not secret-bearing.");
            var value = await resolve(pair.Value[4..], cancellationToken).ConfigureAwait(false);
            result[pair.Key] = value ?? throw new SecretProviderException(
                SecretProviderFailureKind.Unavailable, $"Secret reference '{pair.Value}' did not resolve.");
        }
        return result;
    }
}


public interface ISecretProvider
{
    string Id { get; }
    string Type { get; }
    IReadOnlyList<string> AllowedPrefixes { get; }
    bool SupportsListing { get; }
    bool SupportsVersions { get; }
    Task<SecretValue> ReadAsync(string path, string key, string? version = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetVersionsAsync(string path, CancellationToken cancellationToken = default);
    Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default);
    string? HealthFailure { get; }
    SecretProviderOperationalDetails OperationalDetails => new();
    DateTimeOffset? NextRenewalAt => null;
}

public sealed record SecretProviderOperationalDetails(
    string? Address = null,
    string? KvMount = null,
    string? AuthMethod = null,
    string? AuthRole = null,
    string? AuthMountPath = null,
    string? CaSource = null);

public interface ISecretProviderRegistry
{
    IReadOnlyCollection<ISecretProvider> Providers { get; }
    bool TryGet(string id, out ISecretProvider provider);
}

public interface ISecretResolver
{
    Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default);
    Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default);
}
