using System.Text.Json;

namespace Reeve.Application.Repositories;

public sealed record IndexManifest(
    int SchemaVersion,
    DateTimeOffset? GeneratedAtUtc,
    IReadOnlyList<IndexEntry> Entries,
    IndexPublisher? Publisher = null,
    string? PublisherWarning = null,
    IReadOnlyList<string>? EntryWarnings = null);

public sealed record IndexPublisher(
    string? Name,
    string PublicKeyMlDsa65,
    string? SignedBy);

public sealed record IndexEntry(
    string Type,
    string Id,
    string? Source,
    string? Repo,
    string? Ref,
    string? Version,
    string? Digest,
    bool Yanked,
    string? Reason);

public sealed class IndexManifestException(string message) : Exception(message);

public static class IndexManifestLimits
{
    public const int Type = 20;
    public const int Id = 200;
    public const int Source = 40;
    public const int Repo = 400;
    public const int Ref = 400;
    public const int Version = 100;
    public const int Digest = 100;
    public const int Reason = 500;
    public const int PublisherSignedBy = 200;
    public const int PluginRepositorySlug = 200;
    public const int BlueprintRepositoryBranch = 200;
}

public static class IndexManifestParser
{
    private static readonly HashSet<string> KnownTypes = new(StringComparer.OrdinalIgnoreCase) { "plugin", "widget", "blueprint" };

    public static IndexManifest Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new IndexManifestException("Index file is empty.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new IndexManifestException($"Index file is not valid JSON: {ex.Message}"); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new IndexManifestException("Index root must be an object.");

            if (!root.TryGetProperty("schemaVersion", out var sv) || sv.ValueKind != JsonValueKind.Number || sv.GetInt32() != 1)
                throw new IndexManifestException("Index schemaVersion must be 1.");

            var generated = ReadGeneratedAt(root);

            if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
                throw new IndexManifestException("Index must contain an 'entries' array.");

            var entryWarnings = new List<string>();
            var entries = ReadEntries(entriesEl, entryWarnings);

            var publisher = ReadPublisher(root, out var publisherWarning);

            return new IndexManifest(1, generated, entries, publisher, publisherWarning, entryWarnings);
        }
    }

    private static DateTimeOffset? ReadGeneratedAt(JsonElement root)
    {
        DateTimeOffset? generated = null;
        if (root.TryGetProperty("generatedAtUtc", out var g) && g.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(g.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
            generated = parsed;
        return generated;
    }

    private static List<IndexEntry> ReadEntries(JsonElement entriesEl, List<string> entryWarnings)
    {
        var entries = new List<IndexEntry>();
        var seen = new HashSet<(string Type, string Id)>();
        foreach (var el in entriesEl.EnumerateArray())
        {
            if (ReadEntry(el, seen, entryWarnings) is { } entry)
                entries.Add(entry);
        }

        return entries;
    }

    private static IndexEntry? ReadEntry(JsonElement el, HashSet<(string Type, string Id)> seen, List<string> entryWarnings)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;

        var type = ReadString(el, "type");
        var id = ReadString(el, "id")?.Trim();
        if (string.IsNullOrWhiteSpace(type) || !KnownTypes.Contains(type))
            return null;
        if (string.IsNullOrWhiteSpace(id))
            throw new IndexManifestException("Index entry is missing 'id'.");

        var yanked = el.TryGetProperty("yanked", out var y) && y.ValueKind == JsonValueKind.True;
        var version = ReadString(el, "version");
        var source = ReadString(el, "source");

        if (!yanked && (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(version)))
            throw new IndexManifestException($"Index entry '{id}' must declare 'source' and 'version' unless yanked.");

        var entry = new IndexEntry(
            type.ToLowerInvariant(),
            id,
            source,
            ReadString(el, "repo"),
            ReadString(el, "ref"),
            version,
            ReadString(el, "digest"),
            yanked,
            ReadString(el, "reason"));

        if (OverLongField(entry) is { } field)
        {
            entryWarnings.Add($"index entry '{Truncate(id)}' ({entry.Type}): '{field}' is longer than the host stores; skipping it.");
            return null;
        }
        if (!seen.Add((entry.Type, entry.Id)))
        {
            entryWarnings.Add($"index entry '{id}' ({entry.Type}) appears more than once; keeping the first and skipping the duplicate.");
            return null;
        }
        return entry;
    }

    private static IndexPublisher? ReadPublisher(JsonElement root, out string? warning)
    {
        warning = null;

        if (!root.TryGetProperty("publisher", out var el))
            return null;

        if (el.ValueKind != JsonValueKind.Object)
        {
            warning = "index 'publisher' must be an object; ignoring it.";
            return null;
        }

        var rawKey = ReadString(el, "publicKeyMlDsa65")?.Trim();
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            warning = "index 'publisher' block declares no 'publicKeyMlDsa65'; ignoring it.";
            return null;
        }

        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(rawKey);
        }
        catch (FormatException)
        {
            warning = "index 'publisher' public key is not valid base64; ignoring it.";
            return null;
        }

        if (keyBytes.Length != 1952)
        {
            warning = $"index 'publisher' public key must decode to 1952 bytes (got {keyBytes.Length}); ignoring it.";
            return null;
        }

        var signedBy = ReadString(el, "signedBy")?.Trim();
        if (signedBy?.Length > IndexManifestLimits.PublisherSignedBy)
        {
            warning = $"index 'publisher' signedBy is longer than {IndexManifestLimits.PublisherSignedBy} characters; ignoring it.";
            return null;
        }

        return new IndexPublisher(ReadString(el, "name")?.Trim(), rawKey, signedBy);
    }

    public static string? PluginRepositorySlug(string? source, string? repo, string? reference) =>
        source?.Trim().ToLowerInvariant() switch
        {
            "oci" => OciReference.TryParse(reference, out var oci) ? $"{oci.Registry}/{oci.Repository}" : null,
            "github" or "github-release" => string.IsNullOrWhiteSpace(repo) ? null : repo.Trim(),
            _ => null,
        };

    private static string? OverLongField(IndexEntry entry)
    {
        if (entry.Id.Length > IndexManifestLimits.Id) return "id";
        if (entry.Source?.Length > IndexManifestLimits.Source) return "source";
        if (entry.Repo?.Length > IndexManifestLimits.Repo) return "repo";
        if (entry.Ref?.Length > IndexManifestLimits.Ref) return "ref";
        if (entry.Version?.Length > IndexManifestLimits.Version) return "version";
        if (entry.Digest?.Length > IndexManifestLimits.Digest) return "digest";
        if (entry.Reason?.Length > IndexManifestLimits.Reason) return "reason";
        return OverLongMaterializedField(entry);
    }

    private static string? OverLongMaterializedField(IndexEntry entry) => entry.Type switch
    {
        "plugin" when PluginRepositorySlug(entry.Source, entry.Repo, entry.Ref)?.Length > IndexManifestLimits.PluginRepositorySlug
            => string.Equals(entry.Source?.Trim(), "oci", StringComparison.OrdinalIgnoreCase) ? "ref" : "repo",
        "blueprint" when entry.Ref?.Length > IndexManifestLimits.BlueprintRepositoryBranch => "ref",
        _ => null,
    };

    private static string Truncate(string id) => id.Length > 80 ? id[..80] + "…" : id;

    private static string? ReadString(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
