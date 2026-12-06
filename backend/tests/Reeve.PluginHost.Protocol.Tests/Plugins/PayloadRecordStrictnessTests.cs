using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PayloadRecordStrictnessTests
{
    private static readonly Assembly Protocol = typeof(PoolPluginJson).Assembly;

    public static TheoryData<string> Samples => new(AllEntries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Samples))]
    public void A_payload_record_refuses_a_missing_member_and_a_null_for_a_member_that_is_not_nullable(string name)
    {
        var (value, info) = AllEntries()[name];
        var original = JsonSerializer.Serialize(value, info);
        var written = JsonNode.Parse(original)!;
        var mutations = new List<(string Path, bool Remove, Func<JsonNode> Mutated)>();
        Collect(value, written, "$", mutations);

        JsonSerializer.Deserialize(original, info).Should().NotBeNull();
        foreach (var (path, remove, mutated) in mutations)
        {
            var copy = mutated().ToJsonString();
            var act = () => JsonSerializer.Deserialize(copy, info);
            act.Should().Throw<JsonException>($"{name}: {path} {(remove ? "removed" : "set to null")} must be refused");
        }
    }

    [Fact]
    public void Every_payload_record_of_the_protocol_has_a_sample()
    {
        var sampled = AllEntries().Values.SelectMany(entry => RecordTypesOf(entry.Value)).ToHashSet();
        var wire = WireRecordTypes();

        wire.Should().HaveCountGreaterThan(50, "the records of the plugin wire are found");
        wire.Where(type => !sampled.Contains(type)).Should().BeEmpty("a record without a sample is not checked for required members");
    }

    [Fact]
    public void No_constructor_parameter_of_a_wire_record_has_a_default_value()
    {
        var withDefault = WireRecordTypes()
            .SelectMany(type => type.GetConstructors().SelectMany(constructor => constructor.GetParameters())
                .Where(parameter => parameter.HasDefaultValue)
                .Select(parameter => $"{type.Name}.{parameter.Name}"))
            .ToList();

        withDefault.Should().BeEmpty("a defaulted parameter is optional on the wire, and an absent member must be refused");
    }

    [Fact]
    public void No_wire_record_has_a_settable_member_that_is_not_a_constructor_parameter()
    {
        var outside = WireRecordTypes()
            .SelectMany(type =>
            {
                var parameters = type.GetConstructors().SelectMany(constructor => constructor.GetParameters()).Select(parameter => parameter.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.SetMethod is { IsPublic: true } && !parameters.Contains(property.Name))
                    .Select(property => $"{type.Name}.{property.Name}");
            })
            .ToList();

        outside.Should().BeEmpty("a member outside the constructor is optional on the wire, and an absent member must be refused");
    }

    private static List<Type> WireRecordTypes() => Protocol.GetTypes()
        .Where(type => type.Namespace == typeof(PoolPluginJson).Namespace && type.IsSealed && !type.IsAbstract && type.GetMethod("<Clone>$") is not null)
        .ToList();

    private static Dictionary<string, (object Value, JsonTypeInfo Info)> AllEntries() => WireSamples.All();

    private static IEnumerable<Type> RecordTypesOf(object? value)
    {
        var types = new HashSet<Type>();
        Walk(value, types, new HashSet<object>(ReferenceEqualityComparer.Instance));
        return types;
    }

    private static void Walk(object? value, HashSet<Type> types, HashSet<object> seen)
    {
        if (value is null || value is string)
        {
            return;
        }

        var type = value.GetType();
        if (!type.IsValueType && !seen.Add(value))
        {
            return;
        }

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                Walk(entry.Value, types, seen);
            }

            return;
        }

        if (value is IEnumerable items)
        {
            foreach (var item in items)
            {
                Walk(item, types, seen);
            }

            return;
        }

        if (!IsRecord(type))
        {
            return;
        }

        types.Add(type);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length == 0)
            {
                Walk(property.GetValue(value), types, seen);
            }
        }
    }

    private static bool IsRecord(Type type) =>
        !type.IsArray && !type.IsEnum && (type.IsClass || type.IsValueType) && type.Assembly == Protocol;

    private static void Collect(object? value, JsonNode written, string path, List<(string, bool, Func<JsonNode>)> mutations)
    {
        if (value is null || written is null)
        {
            return;
        }

        if (value is IDictionary dictionary && written is JsonObject dictionaryNode)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                Collect(entry.Value, dictionaryNode[entry.Key.ToString()!]!, $"{path}[{entry.Key}]", mutations);
            }

            return;
        }

        if (value is IEnumerable items and not string && written is JsonArray array)
        {
            var index = 0;
            foreach (var item in items)
            {
                Collect(item, array[index]!, $"{path}[{index}]", mutations);
                index++;
            }

            return;
        }

        if (!IsRecord(value.GetType()) || written is not JsonObject node)
        {
            return;
        }

        var nullability = new NullabilityInfoContext();
        var constructor = value.GetType().GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var key = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var member = node[key];
            var parameter = constructor.GetParameters().FirstOrDefault(p => string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            var required = parameter is { HasDefaultValue: false };
            if (required && node.ContainsKey(key))
            {
                mutations.Add(($"{path}.{key}", true, () => Rebuilt(written, path, key, remove: true)));
            }

            if (required && nullability.Create(property).ReadState == NullabilityState.NotNull && !property.PropertyType.IsValueType)
            {
                mutations.Add(($"{path}.{key}", false, () => Rebuilt(written, path, key, remove: false)));
            }

            if (member is not null)
            {
                Collect(property.GetValue(value), member, $"{path}.{key}", mutations);
            }
        }
    }

    private static JsonNode Rebuilt(JsonNode node, string path, string key, bool remove)
    {
        var root = node;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        var copy = JsonNode.Parse(root.ToJsonString())!;
        var target = Navigate(copy, path);
        var owner = target.AsObject();
        if (remove)
        {
            owner.Remove(key);
        }
        else
        {
            owner[key] = null;
        }

        return copy;
    }

    private static JsonNode Navigate(JsonNode root, string path)
    {
        var current = root;
        var rest = path[1..];
        while (rest.Length > 0)
        {
            if (rest[0] == '.')
            {
                var end = rest.IndexOfAny(['.', '['], 1);
                end = end < 0 ? rest.Length : end;
                current = current[rest[1..end]]!;
                rest = rest[end..];
            }
            else
            {
                var end = rest.IndexOf(']');
                var token = rest[1..end];
                current = int.TryParse(token, out var index) && current is JsonArray array ? array[index]! : current[token]!;
                rest = rest[(end + 1)..];
            }
        }

        return current;
    }
}
