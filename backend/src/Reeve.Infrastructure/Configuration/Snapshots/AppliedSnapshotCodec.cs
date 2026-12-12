using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal enum AppliedSnapshotSecretKind
{
    Inline,
    File,
    Reference
}

internal sealed record AppliedSnapshotSecretForm(string Field, string Display, AppliedSnapshotSecretKind Kind);

internal sealed record AppliedSnapshotDeclared(
    JsonObject? Tree,
    string? CanonicalText,
    string? Sha,
    IReadOnlyList<AppliedSnapshotSecretForm> Forms,
    IReadOnlyList<string> Problems);

internal sealed record AppliedSnapshotMaterial<TConfig>(TConfig? Config, IReadOnlyList<UnresolvedSnapshotReference> Unresolved, string? Problem)
    where TConfig : class
{
    public IReadOnlyList<string> Unreachable { get; init; } = [];
}

internal sealed class AppliedSnapshotCodec<TConfig>(IAppliedSnapshotDescriptor<TConfig> feature, Func<IConfiguration, TConfig?> bind)
    where TConfig : class
{
    private const string ReferencePlaceholder = "(reference)";

    private readonly string[][] secretPaths = feature.SecretFields.Select(path => path.Split(':')).ToArray();

    public int SchemaVersion => feature.SchemaVersion;

    public AppliedSnapshotDeclared Declare(IConfigurationSection section, string sectionPath)
    {
        var problems = new List<string>();
        var unknown = ManagedSections.UnknownKeys(typeof(TConfig), section);
        problems.AddRange(unknown.Select(key => $"{key} is not a setting of {sectionPath}"));

        var allowedSuffixed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in secretPaths)
            CheckSources(section, path, 0, string.Empty, allowedSuffixed, problems);
        FlagSuffixedKeys(section, section.Path.Length + 1, allowedSuffixed, unknown, problems);
        var carried = Carry(section, problems);
        if (problems.Count > 0) return Failed(problems);

        var (bound, failed) = Bind(carried.Pairs);
        if (failed) return Failed(BindFailureProblems(carried, sectionPath, problems));

        if (bound is null) return Failed([$"{sectionPath} is empty"]);
        var tree = JsonSerializer.SerializeToNode(bound, AppliedSnapshotJson.Options) as JsonObject;
        if (tree is null) return Failed([$"{sectionPath} could not be read"]);

        var decoded = Decode(tree, carried.Expected, problems);
        if (problems.Count > 0) return Failed(problems);

        if (!TryReadCandidate(tree, carried.Expected, out var candidate))
            return Failed([$"{sectionPath} could not be read"]);

        if (candidate is null) return Failed([$"{sectionPath} is empty"]);
        problems.AddRange(feature.Validate(candidate));
        if (problems.Count > 0) return Failed(problems);

        MoveSecretFormsToSuffixedFields(decoded);

        var text = AppliedSnapshotJson.Document(tree, feature.SchemaVersion);
        var forms = decoded.Select(form => new AppliedSnapshotSecretForm(form.Site.Field, form.Site.Display, form.Kind)).ToArray();
        return new AppliedSnapshotDeclared(tree, text, AppliedSnapshotJson.Sha(text), forms, []);
    }

    private List<string> BindFailureProblems(CarriedSection carried, string sectionPath, List<string> problems)
    {
        problems.AddRange(NameUnbindableSites(carried));
        if (problems.Count == 0)
            problems.Add(NameUnreadableSetting(carried.Pairs, carried.Pairs, 0) is { } setting
                ? $"{sectionPath} could not be read: {setting} has a value or shape that does not fit its setting"
                : $"{sectionPath} could not be read");
        return problems;
    }

    private bool TryReadCandidate(JsonObject tree, IReadOnlyDictionary<int, string> expected, out TConfig? candidate)
    {
        var probe = tree.DeepClone().AsObject();
        foreach (var form in Decode(probe, expected, []).Where(form => form.Kind != AppliedSnapshotSecretKind.Inline))
            form.Site.Container[form.Site.Field] = ReferencePlaceholder;

        try
        {
            candidate = probe.Deserialize<TConfig>(AppliedSnapshotJson.Options);
            return true;
        }
        catch (JsonException)
        {
            candidate = null;
            return false;
        }
    }

    private static void MoveSecretFormsToSuffixedFields(List<DecodedForm> decoded)
    {
        foreach (var form in decoded.Where(form => form.Kind != AppliedSnapshotSecretKind.Inline))
        {
            var suffix = form.Kind == AppliedSnapshotSecretKind.File ? AppliedSnapshotJson.FileSuffix : AppliedSnapshotJson.ReferenceSuffix;
            form.Site.Container.Remove(form.Site.Field);
            form.Site.Container[form.Site.Field + suffix] = form.Value;
        }
    }

    public string StoredDocument(AppliedSnapshotDeclared declared, IDataProtector protector)
    {
        var tree = declared.Tree!.DeepClone().AsObject();
        foreach (var site in Sites(tree))
        {
            if (site.Container[site.Field] is not JsonValue value || !value.TryGetValue<string>(out var inline)) continue;
            site.Container.Remove(site.Field);
            site.Container[site.Field + AppliedSnapshotJson.ProtectedSuffix] = protector.Protect(inline);
        }

        return AppliedSnapshotJson.Document(tree, feature.SchemaVersion);
    }

    public string? Unprotect(JsonObject config, IDataProtector protector)
    {
        foreach (var site in Sites(config))
        {
            if (site.Container[site.Field + AppliedSnapshotJson.ProtectedSuffix] is not JsonValue sealedValue
                || !sealedValue.TryGetValue<string>(out var payload)) continue;
            try
            {
                var inline = protector.Unprotect(payload);
                site.Container.Remove(site.Field + AppliedSnapshotJson.ProtectedSuffix);
                site.Container[site.Field] = inline;
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return $"The inline value of {site.Display} cannot be unprotected";
            }
        }

        return null;
    }

    public async Task<AppliedSnapshotMaterial<TConfig>> MaterialiseAsync(
        JsonObject tree, ISecretResolver resolver, IKnownSecretRegistry registry, string role, CancellationToken deadline, CancellationToken cancellationToken,
        bool tolerateUnresolved = false)
    {
        var work = tree.DeepClone().AsObject();
        var sites = Sites(work).Select(site => (Site: site, Source: SourceOf(site))).ToArray();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(deadline, cancellationToken);
        var outcomes = await Task.WhenAll(sites.Select(item => ResolveSiteAsync(item.Site.Display, item.Source, resolver, bounded.Token, cancellationToken)))
            .ConfigureAwait(false);

        var unresolved = new List<UnresolvedSnapshotReference>();
        var unreachable = sites.Where((_, index) => outcomes[index].Unreachable).Select(item => item.Site.Display).ToArray();
        for (var index = 0; index < sites.Length; index++)
        {
            var (site, source) = sites[index];
            var outcome = outcomes[index];
            if (source.Kind == SiteKind.File) site.Container.Remove(site.Field + AppliedSnapshotJson.FileSuffix);
            if (source.Kind == SiteKind.Reference) site.Container.Remove(site.Field + AppliedSnapshotJson.ReferenceSuffix);
            if (outcome.Unresolved is { } missing)
            {
                unresolved.Add(missing);
                continue;
            }

            if (outcome.Value is null) continue;
            registry.Register($"applied-snapshot:{feature.Feature}:{role}:{site.Display}", outcome.Value);
            site.Container[site.Field] = outcome.Value;
        }

        if (unresolved.Count > 0 && !tolerateUnresolved) return new AppliedSnapshotMaterial<TConfig>(null, unresolved, null) { Unreachable = unreachable };
        try
        {
            var config = work.Deserialize<TConfig>(AppliedSnapshotJson.Options);
            return config is null
                ? new AppliedSnapshotMaterial<TConfig>(null, [], "The snapshot holds no configuration")
                : new AppliedSnapshotMaterial<TConfig>(config, unresolved, null) { Unreachable = unreachable };
        }
        catch (JsonException)
        {
            return new AppliedSnapshotMaterial<TConfig>(null, [], "The snapshot does not fit the configuration record of this build");
        }
    }

    private static SiteSource SourceOf(SecretSite site)
    {
        if (site.Container[site.Field] is JsonValue inline && inline.TryGetValue<string>(out var inlineValue))
            return new SiteSource(SiteKind.Inline, inlineValue);
        if (site.Container[site.Field + AppliedSnapshotJson.FileSuffix] is JsonValue fileNode && fileNode.TryGetValue<string>(out var path))
            return new SiteSource(SiteKind.File, path);
        if (site.Container[site.Field + AppliedSnapshotJson.ReferenceSuffix] is JsonValue referenceNode && referenceNode.TryGetValue<string>(out var reference))
            return new SiteSource(SiteKind.Reference, reference);
        return new SiteSource(SiteKind.None, null);
    }

    private static async Task<SiteOutcome> ResolveSiteAsync(
        string display, SiteSource source, ISecretResolver resolver, CancellationToken bounded, CancellationToken caller)
    {
        switch (source.Kind)
        {
            case SiteKind.Inline:
                return new SiteOutcome(source.Value, null);
            case SiteKind.File:
            {
                var (contents, fileUnreachable) = await ReadFileAsync(source.Value!, bounded).ConfigureAwait(false);
                caller.ThrowIfCancellationRequested();
                return contents is null
                    ? new SiteOutcome(null, new UnresolvedSnapshotReference(display, source.Value!), fileUnreachable)
                    : new SiteOutcome(contents, null);
            }

            case SiteKind.Reference:
                var unreachable = false;
                try
                {
                    var secret = await resolver.ResolveAsync(source.Value!, bounded).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(secret.Value)) return new SiteOutcome(secret.Value, null);
                }
                catch (SecretProviderException exception) when (!caller.IsCancellationRequested)
                {
                    unreachable = exception.Kind == SecretProviderFailureKind.Unavailable;
                }
                catch (Exception) when (!caller.IsCancellationRequested)
                {
                    unreachable = true;
                }

                caller.ThrowIfCancellationRequested();
                return new SiteOutcome(null, new UnresolvedSnapshotReference(display, source.Value!), unreachable);
            default:
                return new SiteOutcome(null, null);
        }
    }

    private enum SiteKind
    {
        None,
        Inline,
        File,
        Reference
    }

    private readonly record struct SiteSource(SiteKind Kind, string? Value);

    private readonly record struct SiteOutcome(string? Value, UnresolvedSnapshotReference? Unresolved, bool Unreachable = false);

    private static async Task<(string? Value, bool Unreachable)> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var value = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (value.EndsWith("\r\n", StringComparison.Ordinal)) value = value[..^2];
            else if (value.EndsWith('\n')) value = value[..^1];
            return (string.IsNullOrWhiteSpace(value) ? null : value, false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, false);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            return (null, true);
        }
    }

    private static AppliedSnapshotDeclared Failed(IReadOnlyList<string> problems) => new(null, null, null, [], problems);

    private IEnumerable<SecretSite> Sites(JsonObject tree)
    {
        foreach (var path in secretPaths)
        {
            foreach (var site in WalkTree(tree, path, 0, string.Empty))
                yield return site;
        }
    }

    private static IEnumerable<SecretSite> WalkTree(JsonNode? node, string[] path, int index, string display)
    {
        if (index == path.Length - 1)
        {
            if (node is JsonObject container) yield return new SecretSite(container, path[index], display + path[index]);
            yield break;
        }

        var segment = path[index];
        if (segment != "*")
        {
            if (node is not JsonObject properties) yield break;
            foreach (var site in WalkTree(properties[segment], path, index + 1, display + segment + ":"))
                yield return site;
            yield break;
        }

        foreach (var site in WalkWildcard(node, path, index, display))
            yield return site;
    }

    private static IEnumerable<SecretSite> WalkWildcard(JsonNode? node, string[] path, int index, string display)
    {
        if (node is JsonArray items)
        {
            for (var position = 0; position < items.Count; position++)
            {
                foreach (var site in WalkTree(items[position], path, index + 1, display + position + ":"))
                    yield return site;
            }
        }
        else if (node is JsonObject map)
        {
            foreach (var pair in map.ToArray())
            {
                foreach (var site in WalkTree(pair.Value, path, index + 1, display + pair.Key + ":"))
                    yield return site;
            }
        }
    }

    private (TConfig? Value, bool Failed) Bind(IEnumerable<KeyValuePair<string, string?>> pairs)
    {
        try
        {
            return (bind(new ConfigurationBuilder().AddInMemoryCollection(pairs).Build()), false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or ArgumentException or OverflowException
            && !DatabaseContention.IsDatabaseFault(exception))
        {
            return (null, true);
        }
    }

    private string? NameUnreadableSetting(
        List<KeyValuePair<string, string?>> all, List<KeyValuePair<string, string?>> scope, int depth)
    {
        foreach (var group in scope.GroupBy(pair => pair.Key.Split(':')[Math.Min(depth, pair.Key.Split(':').Length - 1)], StringComparer.Ordinal))
        {
            var members = group.ToList();
            if (!Bind(all.Where(pair => !members.Contains(pair))).Failed)
            {
                var named = string.Join(':', members[0].Key.Split(':').Take(depth + 1));
                return members.Any(pair => pair.Key.Split(':').Length > depth + 1) ? NameUnreadableSetting(all, members, depth + 1) ?? named : named;
            }
        }

        return null;
    }

    private IEnumerable<string> NameUnbindableSites(CarriedSection carried)
    {
        var bare = carried.Pairs.Except(carried.SitePairs.Values).ToArray();
        if (Bind(bare).Failed) yield break;
        foreach (var (id, display) in carried.Expected)
        {
            if (Bind([.. bare, carried.SitePairs[id]]).Failed)
                yield return $"{display} is a secret setting whose value cannot be a secret reference or file";
        }
    }

    private CarriedSection Carry(IConfigurationSection section, List<string> problems)
    {
        var pairs = new List<KeyValuePair<string, string?>>();
        var expected = new Dictionary<int, string>();
        var sitePairs = new Dictionary<int, KeyValuePair<string, string?>>();
        Visit(section, [], new Walk(pairs, expected, sitePairs, problems));
        return new CarriedSection(pairs, expected, sitePairs);
    }

    private void Visit(IConfigurationSection node, string[] chain, Walk walk)
    {
        foreach (var child in node.GetChildren())
        {
            string[] next = [.. chain, child.Key];
            var children = child.GetChildren().ToArray();
            if (children.Length == 0 || child.Value is not null) Emit(next, child.Value, walk);
            if (children.Length > 0) Visit(child, next, walk);
        }
    }

    private void Emit(string[] chain, string? value, Walk walk)
    {
        var display = string.Join(':', chain);
        if (value is not null && value.StartsWith(AppliedSnapshotJson.CarrierPrefix, StringComparison.Ordinal))
        {
            walk.Problems.Add($"{display} holds a value that this kernel reserves");
            return;
        }

        var last = chain[^1];
        var kind = last.EndsWith(AppliedSnapshotJson.FileSuffix, StringComparison.OrdinalIgnoreCase) ? "file"
            : last.EndsWith(AppliedSnapshotJson.ReferenceSuffix, StringComparison.OrdinalIgnoreCase) ? "ref" : null;
        if (kind is null)
        {
            walk.Pairs.Add(new KeyValuePair<string, string?>(display, value));
            return;
        }

        var field = last[..^(kind == "file" ? AppliedSnapshotJson.FileSuffix.Length : AppliedSnapshotJson.ReferenceSuffix.Length)];
        if (!IsSecretSite(chain[..^1], field))
        {
            walk.Pairs.Add(new KeyValuePair<string, string?>(display, value));
            return;
        }

        if (string.IsNullOrEmpty(value)) return;
        var id = walk.Expected.Count;
        var site = string.Join(':', [.. chain[..^1], field]);
        var pair = new KeyValuePair<string, string?>(site, $"{AppliedSnapshotJson.CarrierPrefix}{kind}:{id}:{value}");
        walk.Expected[id] = site;
        walk.SitePairs[id] = pair;
        walk.Pairs.Add(pair);
    }

    private bool IsSecretSite(string[] parents, string field) => secretPaths.Any(path =>
        path.Length == parents.Length + 1
        && string.Equals(path[^1], field, StringComparison.OrdinalIgnoreCase)
        && Enumerable.Range(0, parents.Length).All(index => path[index] == "*" || string.Equals(path[index], parents[index], StringComparison.OrdinalIgnoreCase)));

    private static (AppliedSnapshotSecretKind Kind, int Id, string Value) ParseCarrier(string text)
    {
        var rest = text[AppliedSnapshotJson.CarrierPrefix.Length..];
        var kindEnd = rest.IndexOf(':');
        var idEnd = rest.IndexOf(':', kindEnd + 1);
        var kind = rest[..kindEnd] == "file" ? AppliedSnapshotSecretKind.File : AppliedSnapshotSecretKind.Reference;
        return (kind, int.Parse(rest[(kindEnd + 1)..idEnd], System.Globalization.CultureInfo.InvariantCulture), rest[(idEnd + 1)..]);
    }

    private List<DecodedForm> Decode(JsonObject tree, IReadOnlyDictionary<int, string> expected, List<string> problems)
    {
        var sites = Sites(tree).ToArray();
        var siteKeys = sites.Select(site => (site.Container, site.Field)).ToHashSet();
        var carriedAt = new Dictionary<(JsonObject, string), (AppliedSnapshotSecretKind Kind, int Id, string Value)>();
        foreach (var carrier in Carriers(tree, string.Empty))
        {
            var parsed = ParseCarrier(carrier.Text);
            if (carrier.Container is null || !siteKeys.Contains((carrier.Container, carrier.Key!)))
                problems.Add($"{carrier.Display} holds a secret reference or file but is not a secret setting");
            else
                carriedAt[(carrier.Container, carrier.Key!)] = parsed;
        }

        foreach (var (_, display) in expected.Where(pair => carriedAt.Values.All(carried => carried.Id != pair.Key)))
            problems.Add($"{display} could not be placed in the configuration record, so its secret reference or file would have been dropped");

        var decoded = new List<DecodedForm>();
        foreach (var site in sites)
        {
            if (carriedAt.TryGetValue((site.Container, site.Field), out var carried))
                decoded.Add(new DecodedForm(site, carried.Kind, carried.Value));
            else if (site.Container[site.Field] is JsonValue inline && inline.TryGetValue<string>(out var text))
                decoded.Add(new DecodedForm(site, AppliedSnapshotSecretKind.Inline, text));
        }

        return decoded;
    }

    private static IEnumerable<(string Display, JsonObject? Container, string? Key, string Text)> Carriers(JsonNode? node, string display)
    {
        switch (node)
        {
            case JsonObject properties:
                foreach (var carrier in ObjectCarriers(properties, display))
                    yield return carrier;
                break;
            case JsonArray items:
                foreach (var carrier in ArrayCarriers(items, display))
                    yield return carrier;
                break;
        }
    }

    private static IEnumerable<(string Display, JsonObject? Container, string? Key, string Text)> ObjectCarriers(JsonObject properties, string display)
    {
        foreach (var property in properties.ToArray())
        {
            if (property.Value is JsonValue value && value.TryGetValue<string>(out var text) && text.StartsWith(AppliedSnapshotJson.CarrierPrefix, StringComparison.Ordinal))
                yield return (display + property.Key, properties, property.Key, text);
            else
                foreach (var nested in Carriers(property.Value, display + property.Key + ":"))
                    yield return nested;
        }
    }

    private static IEnumerable<(string Display, JsonObject? Container, string? Key, string Text)> ArrayCarriers(JsonArray items, string display)
    {
        for (var position = 0; position < items.Count; position++)
        {
            if (items[position] is JsonValue value && value.TryGetValue<string>(out var text) && text.StartsWith(AppliedSnapshotJson.CarrierPrefix, StringComparison.Ordinal))
                yield return (display + position, null, null, text);
            else
                foreach (var nested in Carriers(items[position], display + position + ":"))
                    yield return nested;
        }
    }

    private static void CheckSources(
        IConfigurationSection node, string[] path, int index, string display, HashSet<string> allowedSuffixed, List<string> problems)
    {
        if (index == path.Length - 1)
        {
            var field = path[index];
            allowedSuffixed.Add($"{node.Path}:{field}{AppliedSnapshotJson.FileSuffix}");
            allowedSuffixed.Add($"{node.Path}:{field}{AppliedSnapshotJson.ReferenceSuffix}");
            var plain = node[field];
            var file = node[field + AppliedSnapshotJson.FileSuffix];
            var reference = node[field + AppliedSnapshotJson.ReferenceSuffix];
            var declared = new[] { plain is not null, !string.IsNullOrEmpty(file), !string.IsNullOrEmpty(reference) }.Count(set => set);
            if (declared > 1)
                problems.Add($"{display}{field} has more than one source; declare one of {field}, {field}{AppliedSnapshotJson.FileSuffix} and {field}{AppliedSnapshotJson.ReferenceSuffix}");
            return;
        }

        var segment = path[index];
        if (segment != "*")
        {
            CheckSources(node.GetSection(segment), path, index + 1, display + segment + ":", allowedSuffixed, problems);
            return;
        }

        foreach (var child in node.GetChildren())
            CheckSources(child, path, index + 1, display + child.Key + ":", allowedSuffixed, problems);
    }

    private static void FlagSuffixedKeys(
        IConfigurationSection section, int pathOffset, HashSet<string> allowed, IReadOnlyList<string> unknown, List<string> problems)
    {
        foreach (var child in section.GetChildren())
        {
            var suffixed = child.Key.EndsWith(AppliedSnapshotJson.FileSuffix, StringComparison.OrdinalIgnoreCase)
                || child.Key.EndsWith(AppliedSnapshotJson.ReferenceSuffix, StringComparison.OrdinalIgnoreCase);
            var relative = child.Path[pathOffset..];
            if (suffixed && !allowed.Contains(child.Path) && !unknown.Contains(relative, StringComparer.OrdinalIgnoreCase))
                problems.Add($"{relative} is not a secret setting");
            FlagSuffixedKeys(child, pathOffset, allowed, unknown, problems);
        }
    }

    private sealed record SecretSite(JsonObject Container, string Field, string Display);

    private sealed record CarriedSection(
        List<KeyValuePair<string, string?>> Pairs, Dictionary<int, string> Expected, Dictionary<int, KeyValuePair<string, string?>> SitePairs);

    private sealed record Walk(
        List<KeyValuePair<string, string?>> Pairs, Dictionary<int, string> Expected, Dictionary<int, KeyValuePair<string, string?>> SitePairs, List<string> Problems);

    private sealed record DecodedForm(SecretSite Site, AppliedSnapshotSecretKind Kind, string Value);
}
