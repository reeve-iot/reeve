namespace Reeve.Application.Repositories;

public sealed record OciReference(string Registry, string Repository, string Reference, bool IsDigest)
{
    public string Scheme { get; init; } = ComputeScheme(Registry);

    private static string ComputeScheme(string registry)
    {
        var host = registry.StartsWith('[')
            ? registry[1..Math.Max(1, registry.IndexOf(']'))]
            : registry.Split(':')[0];
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "::1"
            ? "http"
            : "https";
    }

    public string ManifestUrl => $"{Scheme}://{Registry}/v2/{Repository}/manifests/{Reference}";

    public string BlobUrl(string digest) => $"{Scheme}://{Registry}/v2/{Repository}/blobs/{digest}";

    public string TagsListUrl => $"{Scheme}://{Registry}/v2/{Repository}/tags/list";

    public string Host => Registry;

    public static bool TryParse(string? value, out OciReference reference)
        => TryParse(value, null, out reference);

    public static bool TryParse(string? value, IReadOnlySet<string>? plainHttpRegistries, out OciReference reference)
    {
        reference = null!;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var raw = value.Trim();
        if (raw.StartsWith("oci://", StringComparison.OrdinalIgnoreCase)) raw = raw["oci://".Length..];

        var firstSlash = raw.IndexOf('/');
        if (firstSlash <= 0) return false;

        var registry = raw[..firstSlash];
        if (!registry.Contains('.') && !registry.Contains(':') &&
            !registry.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = raw[(firstSlash + 1)..];
        if (string.IsNullOrWhiteSpace(rest)) return false;

        SplitReference(rest, out var repository, out var referencePart, out var isDigest);

        if (string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(referencePart))
            return false;
        if (isDigest && !referencePart.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return false;

        reference = new OciReference(registry, repository, referencePart, isDigest);
        if (plainHttpRegistries is { Count: > 0 } && plainHttpRegistries.Contains(registry))
            reference = reference with { Scheme = "http" };
        return true;
    }

    private static void SplitReference(string rest, out string repository, out string referencePart, out bool isDigest)
    {
        var atIndex = rest.IndexOf('@');
        if (atIndex >= 0)
        {
            repository = rest[..atIndex];
            referencePart = rest[(atIndex + 1)..];
            isDigest = true;
        }
        else
        {
            var lastSlash = rest.LastIndexOf('/');
            var colon = rest.LastIndexOf(':');
            if (colon > lastSlash)
            {
                repository = rest[..colon];
                referencePart = rest[(colon + 1)..];
            }
            else
            {
                repository = rest;
                referencePart = "latest";
            }
            isDigest = false;
        }
    }
}

