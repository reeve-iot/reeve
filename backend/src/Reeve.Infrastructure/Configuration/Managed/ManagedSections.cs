using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Reeve.Infrastructure.Configuration.Managed;

public static class ManagedSections
{
    private const int ReasonLength = 300;
    private const int ListedProblems = 3;

    private static readonly string[] SecretSuffixes = ["_FILE", "_REF"];

    public static string PathOf(string section) => $"{ManagedOptions.SectionName}:{section}";

    public static bool IsPresent(IConfiguration configuration, string section) =>
        configuration.GetSection(ManagedOptions.SectionName).GetChildren()
            .Any(child => string.Equals(child.Key, section, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<string> ChildNames(IConfiguration configuration) =>
        configuration.GetSection(ManagedOptions.SectionName).GetChildren().Select(child => child.Key).ToArray();

    internal static ManagedSectionSnapshot Snapshot(IConfiguration configuration, string section)
    {
        var pairs = configuration.GetSection(ManagedOptions.SectionName).AsEnumerable(makePathsRelative: true).ToList();
        var prefix = section + ":";
        var present = false;
        var own = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
        {
            if (string.Equals(key, section, StringComparison.OrdinalIgnoreCase)) present = true;
            else if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                present = true;
                own[key[prefix.Length..]] = value;
            }
        }

        var builder = new StringBuilder();
        foreach (var (key, value) in own)
            builder.Append(key.ToUpperInvariant()).Append('\0').Append(value).Append('\u0001');
        var fingerprint = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
        var root = new ConfigurationBuilder()
            .AddInMemoryCollection(own.Select(pair => new KeyValuePair<string, string?>($"{PathOf(section)}:{pair.Key}", pair.Value)))
            .Build();
        return new ManagedSectionSnapshot(present, root.GetSection(PathOf(section)), fingerprint);
    }

    internal static IReadOnlyList<string> UnknownKeys(Type type, IConfigurationSection section)
    {
        var unknown = new List<string>();
        CollectUnknown(type, section, section.Path.Length + 1, unknown);
        return unknown;
    }

    internal static string Summarise(IReadOnlyList<string> problems)
    {
        var text = string.Join("; ", problems.Take(ListedProblems));
        if (problems.Count > ListedProblems) text += $"; and {problems.Count - ListedProblems} more";
        return text.Length > ReasonLength ? text[..ReasonLength] : text;
    }

    private static void CollectUnknown(Type type, IConfigurationSection section, int pathOffset, List<string> unknown)
    {
        foreach (var child in section.GetChildren())
        {
            var name = child.Key;
            foreach (var suffix in SecretSuffixes)
            {
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && name.Length > suffix.Length)
                {
                    name = name[..^suffix.Length];
                    break;
                }
            }

            var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (property is null || property.GetIndexParameters().Length > 0)
            {
                unknown.Add(child.Path[pathOffset..]);
                continue;
            }

            Descend(property.PropertyType, child, pathOffset, unknown);
        }
    }

    private static void Descend(Type type, IConfigurationSection child, int pathOffset, List<string> unknown)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string) || type.IsPrimitive || type.IsEnum)
        {
            foreach (var nested in child.GetChildren())
                unknown.Add(nested.Path[pathOffset..]);
            return;
        }

        if (!child.GetChildren().Any()) return;
        if (type.GetInterfaces().Append(type).Any(i => i.IsGenericType
            && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))))
            return;
        var element = ElementType(type);
        if (element is null)
        {
            CollectUnknown(type, child, pathOffset, unknown);
            return;
        }

        foreach (var item in child.GetChildren())
            Descend(element, item, pathOffset, unknown);
    }

    private static Type? ElementType(Type type)
    {
        if (type.IsArray) return type.GetElementType();
        if (!typeof(IEnumerable).IsAssignableFrom(type)) return null;
        return type.GetInterfaces().Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
    }
}

internal sealed record ManagedSectionSnapshot(bool Present, IConfigurationSection Section, string Fingerprint);
