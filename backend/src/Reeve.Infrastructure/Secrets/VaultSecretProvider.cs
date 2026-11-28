using System.Globalization;
using System.Net;
using System.Text.Json;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed class VaultProviderOptions
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public string KvMount { get; init; } = "secret";
    public string? Namespace { get; init; }
    public string? CaBundle { get; init; }
    public string[] AllowedPrefixes { get; init; } = [];
    public VaultAuthenticationOptions Auth { get; init; } = new();
}

public sealed class VaultSecretProvider : ISecretProvider, IDisposable
{
    public string Type => "vault";
    private readonly VaultProviderOptions options;
    private readonly HttpClient client;
    private readonly VaultTokenSession session;
    private readonly Uri address;
    public VaultSecretProvider(VaultProviderOptions options, HttpClient client, TimeProvider? timeProvider = null)
    {
        this.options = options;
        this.client = client;
        address = new Uri(options.Address.EndsWith('/') ? options.Address : options.Address + "/", UriKind.Absolute);
        session = new VaultTokenSession(client, address, options.Namespace, options.Auth, timeProvider);
    }

    public string Id => options.Id;
    public IReadOnlyList<string> AllowedPrefixes => options.AllowedPrefixes;
    public bool SupportsListing => true;
    public bool SupportsVersions => true;
    public string? HealthFailure => session.LastAuthFailure;
    public DateTimeOffset? NextRenewalAt => session.NextRenewalAt;
    public SecretProviderOperationalDetails OperationalDetails => new(
        options.Address,
        options.KvMount,
        options.Auth.Method,
        options.Auth.Method.Equals("kubernetes", StringComparison.OrdinalIgnoreCase) ? options.Auth.Kubernetes.Role : null,
        options.Auth.Method.Equals("kubernetes", StringComparison.OrdinalIgnoreCase) ? options.Auth.Kubernetes.MountPath :
            options.Auth.Method.Equals("approle", StringComparison.OrdinalIgnoreCase) ? "approle" : null,
        string.IsNullOrWhiteSpace(options.CaBundle) ? "system" : options.CaBundle.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal) ? "bundle" : "path");
    internal Task MaintainAuthenticationAsync(CancellationToken cancellationToken) => session.MaintainAsync(cancellationToken);

    public async Task<SecretValue> ReadAsync(string path, string key, string? version = null, CancellationToken cancellationToken = default)
    {
        ValidatePath(path);
        var query = version is null ? "" : $"?version={Uri.EscapeDataString(version)}";
        using var response = await session.SendAsync(HttpMethod.Get,
            $"v1/{Uri.EscapeDataString(options.KvMount)}/data/{EncodePath(path)}{query}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound && version is not null && await IsDestroyedResponseAsync(response, cancellationToken))
            throw new SecretProviderException(SecretProviderFailureKind.Destroyed, $"Secret version '{version}' at '{Id}:{path}' was destroyed.");
        await EnsureSuccessAsync(response, $"Secret '{Id}:{path}#{key}'", cancellationToken);
        using var json = await ParseAsync(response, cancellationToken);
        var data = json.RootElement.GetProperty("data");
        var metadata = data.GetProperty("metadata");
        if (metadata.TryGetProperty("destroyed", out var destroyed) && destroyed.GetBoolean() ||
            metadata.TryGetProperty("deletion_time", out var deletion) && !string.IsNullOrEmpty(deletion.GetString()))
            throw new SecretProviderException(SecretProviderFailureKind.NotFound, $"Secret version at '{Id}:{path}' is deleted or destroyed.");
        if (!data.GetProperty("data").TryGetProperty(key, out var secret))
            throw new SecretProviderException(SecretProviderFailureKind.NotFound, $"Secret key '{key}' was not found at provider '{Id}:{path}'.");
        return new SecretValue(secret.ValueKind == JsonValueKind.String ? secret.GetString()! : secret.GetRawText(),
            metadata.GetProperty("version").GetInt32().ToString(CultureInfo.InvariantCulture));
    }

    public async Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken = default)
    {
        ValidatePath(path, allowEmpty: true);
        using var response = await session.SendAsync(new HttpMethod("LIST"),
            $"v1/{Uri.EscapeDataString(options.KvMount)}/metadata/{EncodePath(path)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return [];
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        await EnsureSuccessAsync(response, $"Secret path '{Id}:{path}'", cancellationToken);
        using var json = await ParseAsync(response, cancellationToken);
        return json.RootElement.GetProperty("data").GetProperty("keys").EnumerateArray().Select(x => x.GetString()!).ToArray();
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string path, CancellationToken cancellationToken = default)
    {
        ValidatePath(path);
        using var response = await session.SendAsync(HttpMethod.Get,
            $"v1/{Uri.EscapeDataString(options.KvMount)}/metadata/{EncodePath(path)}", cancellationToken);
        await EnsureSuccessAsync(response, $"Secret metadata '{Id}:{path}'", cancellationToken);
        using var json = await ParseAsync(response, cancellationToken);
        return json.RootElement.GetProperty("data").GetProperty("versions").EnumerateObject()
            .Where(item => !item.Value.GetProperty("destroyed").GetBoolean() &&
                (!item.Value.TryGetProperty("deletion_time", out var deletedAt) || string.IsNullOrEmpty(deletedAt.GetString())))
            .Select(item => item.Name).OrderByDescending(version => int.Parse(version, CultureInfo.InvariantCulture)).ToArray();
    }

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await session.ValidateTokenForHealthAsync(cancellationToken);
            using var response = await session.SendAsync(HttpMethod.Get, "v1/sys/health?standbyok=true&perfstandbyok=true", cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                session.SetHealthFailure(null);
                return true;
            }
            session.SetHealthFailure($"Vault health returned HTTP {(int)response.StatusCode}.");
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            session.SetHealthFailure(exception.Message);
            return false;
        }
    }

    private void ValidatePath(string path, bool allowEmpty = false)
    {
        var normalized = path.TrimStart('/');
        if ((!allowEmpty && normalized.Length == 0) || normalized.Split('/').Any(part => part is "." or ".."))
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Vault path must be relative and contain no dot segments.");
        if (!options.AllowedPrefixes.Any(prefix => IsWithinPrefix(normalized, prefix)))
            throw new SecretProviderException(SecretProviderFailureKind.Forbidden, $"Path '{path}' is outside provider '{Id}' allowed prefixes.");
    }

    internal static bool IsWithinPrefix(string path, string prefix)
    {
        var normalized = prefix.Trim('/');
        if (normalized.Length == 0) return false;
        return path.Equals(normalized, StringComparison.Ordinal) ||
            path.StartsWith(normalized + "/", StringComparison.Ordinal);
    }

    private static async Task<bool> IsDestroyedResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            return json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
                metadata.TryGetProperty("destroyed", out var destroyed) && destroyed.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    private static string EncodePath(string path) => string.Join('/', path.Trim('/').Split('/').Select(Uri.EscapeDataString));
    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try { return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken); }
        catch (JsonException exception)
        {
            throw new SecretProviderException(SecretProviderFailureKind.Unavailable, "Vault returned an invalid or empty JSON response.", exception);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string subject, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new SecretProviderException(SecretProviderFailureKind.NotFound, $"{subject} was not found.");
        if (response.StatusCode == HttpStatusCode.BadRequest)
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, $"{subject} was rejected as an invalid request.");
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new SecretProviderException(SecretProviderFailureKind.Forbidden, $"{subject} was forbidden.");
        throw new SecretProviderException(SecretProviderFailureKind.Unavailable,
            $"{subject} failed with HTTP {(int)response.StatusCode}.");
    }

    public void Dispose() => client.Dispose();
}

public sealed class SecretProviderRegistry : ISecretProviderRegistry
{
    private readonly Dictionary<string, ISecretProvider> providers;
    public SecretProviderRegistry(IEnumerable<ISecretProvider> providers)
    {
        var list = providers.ToArray();
        var duplicate = list.GroupBy(provider => provider.Id, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) throw new InvalidOperationException($"Secret provider id '{duplicate.Key}' is configured more than once.");
        foreach (var provider in list)
            if (provider.Id.Length == 0 || provider.Id.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
                throw new InvalidOperationException($"Secret provider id '{provider.Id}' must contain only lowercase letters, digits, and hyphens.");
        this.providers = list.ToDictionary(provider => provider.Id, StringComparer.Ordinal);
        Providers = list;
    }
    public IReadOnlyCollection<ISecretProvider> Providers { get; }
    public bool TryGet(string id, out ISecretProvider provider) => providers.TryGetValue(id, out provider!);
}
