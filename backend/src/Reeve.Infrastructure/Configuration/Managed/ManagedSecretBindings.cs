using Microsoft.Extensions.Configuration;

namespace Reeve.Infrastructure.Configuration.Managed;

public enum ManagedSecretForm
{
    File,
    Reference
}

public readonly record struct ManagedSecret(string? Value, string? Refusal);

public sealed class ManagedSecretBindings
{
    private readonly Dictionary<(string Feature, string Identity, string Field), Bound> bound = [];

    public IReadOnlyCollection<string> Values => bound.Values.Select(item => item.Value).ToArray();

    public void Add(string feature, string? identity, string field, ManagedSecretForm form, string source, string value)
    {
        if (string.IsNullOrWhiteSpace(identity)) return;
        bound[(feature, Normalise(identity), field.ToUpperInvariant())] = new Bound(form, source, value);
    }

    public ManagedSecret Resolve(string feature, string? identity, string field, IConfigurationSection entry)
    {
        var plain = entry[field];
        var file = entry[field + "_FILE"];
        var reference = entry[field + "_REF"];
        var path = Describe(entry, identity, field);
        var declared = new[] { plain is not null, !string.IsNullOrEmpty(file), !string.IsNullOrEmpty(reference) }.Count(set => set);
        if (declared > 1)
            return new ManagedSecret(null, $"{path} has more than one source; declare one of {field}, {field}_FILE and {field}_REF");
        if (declared == 0) return default;
        if (plain is not null) return new ManagedSecret(plain, null);

        var form = file is { Length: > 0 } ? ManagedSecretForm.File : ManagedSecretForm.Reference;
        var source = form == ManagedSecretForm.File ? file! : reference!;
        return !string.IsNullOrWhiteSpace(identity)
            && bound.TryGetValue((feature, Normalise(identity), field.ToUpperInvariant()), out var found)
            && found.Form == form && string.Equals(found.Source, source, StringComparison.Ordinal)
            ? new ManagedSecret(found.Value, null)
            : new ManagedSecret(null, $"{path} is read at start; restart to apply");
    }

    private static string Normalise(string identity) => identity.Trim().ToLowerInvariant();

    private static string Describe(IConfigurationSection entry, string? identity, string field)
    {
        var parent = entry.Path[..entry.Path.LastIndexOf(':')];
        var relative = parent.StartsWith(ManagedOptions.SectionName + ":", StringComparison.OrdinalIgnoreCase)
            ? parent[(ManagedOptions.SectionName.Length + 1)..] : parent;
        return $"{relative}:{(string.IsNullOrWhiteSpace(identity) ? entry.Key : identity.Trim())}:{field}";
    }

    private sealed record Bound(ManagedSecretForm Form, string Source, string Value);
}
