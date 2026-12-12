using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Repositories;

namespace Reeve.Infrastructure.Repositories;

public sealed class OciArtifactClient(
    HttpClient httpClient,
    RepositoryHostPolicy hostPolicy,
    OciRegistryTokenCache tokenCache,
    ILogger<OciArtifactClient> logger) : IOciArtifactClient
{
    private const string Sha256DigestPrefix = "sha256:";
    private const string OciManifest = "application/vnd.oci.image.manifest.v1+json";
    private const string DockerManifest = "application/vnd.docker.distribution.manifest.v2+json";
    private const long MaxBlobBytes = 256L * 1024 * 1024;
    private const long MaxPreallocatedBlobBytes = 64L * 1024 * 1024;

    private const string DefaultRegistryUser = "oauth2";

    public async Task<OciArtifact> PullArtifactAsync(string reference, string? token, CancellationToken cancellationToken = default)
    {
        if (!OciReference.TryParse(reference, hostPolicy.PlainHttpRegistries, out var oci))
            throw new OciPullException($"Invalid OCI reference '{reference}'.");

        var manifestJson = await GetManifestAsync(oci, token, cancellationToken);

        using var doc = JsonDocument.Parse(manifestJson);
        var root = doc.RootElement;

        if (root.TryGetProperty("manifests", out _))
            throw new OciPullException("OCI image indexes (multi-arch) are not supported for artifacts.");

        var (digest, layerMediaType) = ChooseLayer(root);

        var blob = await GetBlobAsync(oci, digest, token, maxBytes: null, cancellationToken);

        var actual = Sha256DigestPrefix + Convert.ToHexString(SHA256.HashData(blob)).ToLowerInvariant();
        if (!string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase))
            throw new OciPullException($"OCI blob digest mismatch: manifest declared {digest} but content hashes to {actual}.");

        return new OciArtifact(blob, digest, layerMediaType);
    }

    public async Task<OciPluginDescriptor> GetPluginDescriptorAsync(string reference, string? token, CancellationToken cancellationToken = default)
    {
        if (!OciReference.TryParse(reference, hostPolicy.PlainHttpRegistries, out var oci))
            throw new OciPullException($"Invalid OCI reference '{reference}'.");

        var (manifestJson, manifestDigest) = await GetManifestWithDigestAsync(oci, token, cancellationToken);

        using var doc = JsonDocument.Parse(manifestJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("manifests", out _))
            throw new OciPullException("OCI image indexes (multi-arch) are not supported for artifacts.");

        if (!root.TryGetProperty("config", out var config) || !config.TryGetProperty("digest", out var cd) || string.IsNullOrWhiteSpace(cd.GetString()))
            throw new OciPullException("OCI manifest has no config blob (expected reeve-plugin.json).");
        var configDigest = cd.GetString()!;
        var configMediaType = config.TryGetProperty("mediaType", out var cmt) ? cmt.GetString() ?? "application/json" : "application/json";

        var (layerDigest, layerMediaType) = ChooseLayer(root);

        var configBlob = await GetBlobAsync(oci, configDigest, token, Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes, cancellationToken);
        var configActual = Sha256Digest(configBlob);
        if (!string.Equals(configActual, configDigest, StringComparison.OrdinalIgnoreCase))
            throw new OciPullException($"OCI config blob digest mismatch: manifest declared {configDigest} but content hashes to {configActual}.");
        return new OciPluginDescriptor(configBlob, configMediaType, layerDigest, layerMediaType, manifestDigest);
    }

    public async Task<string?> ResolveManifestDigestAsync(string reference, string? token, CancellationToken cancellationToken = default)
    {
        if (!OciReference.TryParse(reference, hostPolicy.PlainHttpRegistries, out var oci))
            return null;

        try
        {
            using var response = await SendWithAuthAsync(HttpMethod.Head, oci.ManifestUrl, token, oci, AcceptManifest, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            return response.Headers.TryGetValues("Docker-Content-Digest", out var vals) ? vals.FirstOrDefault() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OciPullException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    public async Task<byte[]> PullBlobAsync(string reference, string digest, string? token, long? maxBytes = null, CancellationToken cancellationToken = default)
    {
        if (!OciReference.TryParse(reference, hostPolicy.PlainHttpRegistries, out var oci))
            throw new OciPullException($"Invalid OCI reference '{reference}'.");
        if (string.IsNullOrWhiteSpace(digest) || !digest.StartsWith(Sha256DigestPrefix, StringComparison.OrdinalIgnoreCase))
            throw new OciPullException($"A sha256 digest is required to pull a blob, got '{digest}'.");

        var blob = await GetBlobAsync(oci, digest, token, maxBytes, cancellationToken);
        var actual = Sha256DigestPrefix + Convert.ToHexString(SHA256.HashData(blob)).ToLowerInvariant();
        if (!string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase))
            throw new OciPullException($"OCI blob digest mismatch: requested {digest} but content hashes to {actual}.");
        return blob;
    }

    public async Task<IReadOnlyList<string>> ListTagsAsync(string reference, string? token, CancellationToken cancellationToken = default)
    {
        if (!OciReference.TryParse(reference, hostPolicy.PlainHttpRegistries, out var oci))
            throw new OciPullException($"Invalid OCI reference '{reference}'.");

        using var response = await SendWithAuthAsync(HttpMethod.Get, oci.TagsListUrl, token, oci, _ => { }, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return [];
        if (!response.IsSuccessStatusCode)
            throw new OciPullException($"Failed to list OCI tags ({(int)response.StatusCode}) for {oci.Repository}.");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!doc.RootElement.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
            return [];
        return tags.EnumerateArray().Select(t => t.GetString()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToArray();
    }

    private static (string Digest, string MediaType) ChooseLayer(JsonElement root)
    {
        if (!root.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array || layers.GetArrayLength() == 0)
            throw new OciPullException("OCI manifest has no layers to pull.");

        JsonElement chosen = default;
        var haveChosen = false;
        foreach (var layer in layers.EnumerateArray())
        {
            var mediaType = layer.TryGetProperty("mediaType", out var mt) ? mt.GetString() : null;
            if (mediaType != null && mediaType.StartsWith("application/vnd.reeve.", StringComparison.OrdinalIgnoreCase))
            {
                chosen = layer;
                haveChosen = true;
                break;
            }
        }
        if (!haveChosen) chosen = layers.EnumerateArray().First();

        var digest = chosen.TryGetProperty("digest", out var d) ? d.GetString() : null;
        if (string.IsNullOrWhiteSpace(digest))
            throw new OciPullException("OCI layer is missing a digest.");
        var layerMediaType = chosen.TryGetProperty("mediaType", out var lmt) ? lmt.GetString() ?? "application/octet-stream" : "application/octet-stream";
        return (digest, layerMediaType);
    }

    private async Task<string> GetManifestAsync(OciReference oci, string? token, CancellationToken ct)
        => (await GetManifestWithDigestAsync(oci, token, ct)).Json;

    private async Task<(string Json, string Digest)> GetManifestWithDigestAsync(OciReference oci, string? token, CancellationToken ct)
    {
        using var response = await SendWithAuthAsync(HttpMethod.Get, oci.ManifestUrl, token, oci, AcceptManifest, ct);
        if (!response.IsSuccessStatusCode)
            throw new OciPullException($"Failed to fetch OCI manifest ({(int)response.StatusCode}) for {oci.Repository}:{oci.Reference}.");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return (System.Text.Encoding.UTF8.GetString(bytes), Sha256Digest(bytes));
    }

    private static string Sha256Digest(byte[] content)
        => Sha256DigestPrefix + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private async Task<byte[]> GetBlobAsync(OciReference oci, string digest, string? token, long? maxBytes, CancellationToken ct)
    {
        var cap = maxBytes ?? MaxBlobBytes;

        using var response = await SendWithAuthAsync(HttpMethod.Get, oci.BlobUrl(digest), token, oci, _ => { }, ct);
        if (!response.IsSuccessStatusCode)
            throw new OciPullException($"Failed to fetch OCI blob ({(int)response.StatusCode}) {digest}.");

        if (response.Content.Headers.ContentLength is long len && len > cap)
            throw new OciBlobTooLargeException(len, cap);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);

        return await ReadBlobBodyAsync(stream, response.Content.Headers.ContentLength, cap, ct);
    }

    private static async Task<byte[]> ReadBlobBodyAsync(Stream stream, long? declared, long cap, CancellationToken ct)
    {
        if (declared > Array.MaxLength)
            throw new OciBlobTooLargeException(declared.Value, Array.MaxLength);

        var buffer = new byte[declared is > 0 ? Math.Min(declared.Value, MaxPreallocatedBlobBytes) : 0];
        var filled = 0;
        var probe = new byte[1];
        while (true)
        {
            int read;
            if (filled < buffer.Length)
            {
                read = await stream.ReadAsync(buffer.AsMemory(filled), ct);
                if (read == 0)
                    break;
                filled += read;
            }
            else
            {
                read = await stream.ReadAsync(probe, ct);
                if (read == 0)
                    break;
                buffer = Grow(buffer, filled);
                buffer[filled++] = probe[0];
            }

            if (filled > cap)
                throw new OciBlobTooLargeException(filled, cap);
        }

        return filled == buffer.Length ? buffer : buffer.AsSpan(0, filled).ToArray();
    }

    private static byte[] Grow(byte[] buffer, int filled)
    {
        if (filled == Array.MaxLength)
            throw new OciBlobTooLargeException(filled + 1L, Array.MaxLength);

        var grown = new byte[(int)Math.Min(Math.Max(buffer.Length * 2L, 81920L), Array.MaxLength)];
        buffer.AsSpan(0, filled).CopyTo(grown);
        return grown;
    }

    private async Task<HttpResponseMessage> SendWithAuthAsync(
        HttpMethod method, string url, string? token, OciReference oci, Action<HttpRequestHeaders> configure, CancellationToken ct)
    {
        var cacheKey = OciRegistryTokenCache.KeyFor(oci.Registry, oci.Repository, token);
        var cached = tokenCache.TryGet(cacheKey);

        var firstRequestToken = cached
            ?? (string.Equals(oci.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? token : null);

        var response = await SendOnceAsync(method, url, firstRequestToken, configure, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;

        if (cached != null) tokenCache.Invalidate(cacheKey);

        var challenge = response.Headers.WwwAuthenticate.FirstOrDefault(h =>
            string.Equals(h.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase));
        if (challenge?.Parameter == null) return response;

        var exchanged = await ExchangeBearerTokenAsync(challenge.Parameter, token, oci, ct);
        if (exchanged == null) return response;

        tokenCache.Set(cacheKey, exchanged.Value.Token, exchanged.Value.Lifetime);

        response.Dispose();
        return await SendOnceAsync(method, url, exchanged.Value.Token, configure, ct);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method, string url, string? bearer, Action<HttpRequestHeaders> configure, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, url);
        configure(request.Headers);
        if (!string.IsNullOrWhiteSpace(bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static void AcceptManifest(HttpRequestHeaders headers)
    {
        headers.Accept.Add(new MediaTypeWithQualityHeaderValue(OciManifest));
        headers.Accept.Add(new MediaTypeWithQualityHeaderValue(DockerManifest));
    }

    private async Task<(string Token, TimeSpan Lifetime)?> ExchangeBearerTokenAsync(
        string challengeParameter, string? credential, OciReference oci, CancellationToken ct)
    {
        try
        {
            var parts = ParseChallenge(challengeParameter);
            if (!parts.TryGetValue("realm", out var realm) || string.IsNullOrWhiteSpace(realm))
                return null;

            var query = new List<string>();
            if (parts.TryGetValue("service", out var service) && !string.IsNullOrWhiteSpace(service))
                query.Add("service=" + Uri.EscapeDataString(service));
            query.Add("scope=" + Uri.EscapeDataString($"repository:{oci.Repository}:pull"));

            var tokenUrl = $"{realm}?{string.Join('&', query)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, tokenUrl);
            if (!string.IsNullOrWhiteSpace(credential) && !TryPresentCredential(request, tokenUrl, credential, oci))
            {
                return null;
            }
            using var resp = await httpClient.SendAsync(request, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));

            return ReadTokenGrant(doc);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "OCI bearer token exchange failed.");
            return null;
        }
    }

    private bool TryPresentCredential(HttpRequestMessage request, string tokenUrl, string credential, OciReference oci)
    {
        if (!Uri.TryCreate(tokenUrl, UriKind.Absolute, out var realmUri)
            || !realmUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("OCI challenge realm is not HTTPS; refusing to present the registry credential.");
            return false;
        }

        if (!ChallengeMayReceiveCredential(oci, realmUri))
        {
            logger.LogWarning(
                "OCI challenge from plain-HTTP registry {Registry} names realm host {RealmHost}; refusing to present the registry credential to a host that is neither the registry nor on the repository host allowlist.",
                oci.Registry, realmUri.Host);
            return false;
        }

        var (user, secret) = SplitCredential(credential);
        var basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{user}:{secret}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        return true;
    }

    private static (string Token, TimeSpan Lifetime)? ReadTokenGrant(JsonDocument doc)
    {
        var lifetime = doc.RootElement.TryGetProperty("expires_in", out var exp)
            && exp.ValueKind == JsonValueKind.Number
            && exp.TryGetInt32(out var seconds)
            && seconds > 0
                ? TimeSpan.FromSeconds(seconds)
                : OciRegistryTokenCache.DefaultLifetime;

        if (doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String)
            return t.GetString() is { Length: > 0 } tok ? (tok, lifetime) : null;
        if (doc.RootElement.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String)
            return at.GetString() is { Length: > 0 } atok ? (atok, lifetime) : null;
        return null;
    }

    private bool ChallengeMayReceiveCredential(OciReference oci, Uri realm) =>
        string.Equals(oci.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        || hostPolicy.IsHostAllowed(realm.Host)
        || hostPolicy.IsHostAllowed($"{realm.Host}:{realm.Port}")
        || (Uri.TryCreate($"{oci.Scheme}://{oci.Registry}", UriKind.Absolute, out var registry)
            && string.Equals(registry.Host, realm.Host, StringComparison.OrdinalIgnoreCase));

    private static (string User, string Secret) SplitCredential(string credential)
    {
        var idx = credential.IndexOf(':');
        return idx > 0
            ? (credential[..idx], credential[(idx + 1)..])
            : (DefaultRegistryUser, credential);
    }

    private static Dictionary<string, string> ParseChallenge(string parameter)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in SplitTopLevelCommas(parameter))
        {
            var eq = segment.IndexOf('=');
            if (eq <= 0) continue;
            var key = segment[..eq].Trim();
            var value = segment[(eq + 1)..].Trim().Trim('"');
            result[key] = value;
        }
        return result;
    }

    private static IEnumerable<string> SplitTopLevelCommas(string input)
    {
        var inQuotes = false;
        var start = 0;
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '"') inQuotes = !inQuotes;
            else if (input[i] == ',' && !inQuotes)
            {
                yield return input[start..i];
                start = i + 1;
            }
        }
        if (start < input.Length) yield return input[start..];
    }
}
