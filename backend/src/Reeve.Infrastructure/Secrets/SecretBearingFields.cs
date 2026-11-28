using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Secrets;

public sealed record SecretFieldSet(bool SchemaKnown, IReadOnlySet<string> Names)
{
    public bool Allows(string fieldName) => Names.Contains(fieldName);
}

public static class SecretBearingFields
{
    public static bool IsSecretField(PluginConfigField field) =>
        field.Sensitive || field.Type == PluginConfigFieldType.Password;

    public static SecretFieldSet Of(IReadOnlyCollection<PluginConfigField>? schema, IEnumerable<string>? recordedOrDeclared)
    {
        var known = schema is not null;
        var declared = new HashSet<string>(recordedOrDeclared ?? [], StringComparer.OrdinalIgnoreCase);
        if (schema is null) return new SecretFieldSet(false, declared);
        var byName = schema.Where(field => !string.IsNullOrWhiteSpace(field.Name))
            .ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in schema)
            if (!string.IsNullOrWhiteSpace(field.Name) && IsSecretField(field)) names.Add(field.Name);
        foreach (var name in declared)
            if (!byName.ContainsKey(name)) names.Add(name);
        return new SecretFieldSet(known, names);
    }
}
