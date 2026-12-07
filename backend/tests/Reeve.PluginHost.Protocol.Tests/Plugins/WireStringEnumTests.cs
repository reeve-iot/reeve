using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class WireStringEnumTests
{
    public static TheoryData<string> Pairs => new(Reachable().Keys.OrderBy(name => name));

    [Fact]
    public void The_walk_finds_the_enums_that_are_known_to_travel()
    {
        var names = Reachable().Values.Select(pair => pair.Enum.Name).ToHashSet();

        names.Should().Contain(["FeedKind", "DeviceType", "CapabilityKind", "UnmappedPropertyValueType", "BasicTileVisibility", "BlockConfigFieldType", "FlowStepMode", "FlowEndReason", "FlowResultKind"]);
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void A_number_for_a_string_enum_is_refused(string pair)
    {
        var (context, enumType) = Reachable()[pair];
        var first = Enum.GetValues(enumType).GetValue(0)!;

        var named = JsonSerializer.Deserialize(JsonSerializer.Serialize(first, enumType, context.Options), enumType, context.Options);
        var number = () => JsonSerializer.Deserialize("0", enumType, context.Options);
        var numberText = () => JsonSerializer.Deserialize("\"0\"", enumType, context.Options);
        var undefined = () => JsonSerializer.Deserialize("7777", enumType, context.Options);

        named.Should().Be(first);
        number.Should().Throw<JsonException>();
        numberText.Should().Throw<JsonException>();
        undefined.Should().Throw<JsonException>();
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void A_list_of_names_or_another_case_for_a_string_enum_is_refused(string pair)
    {
        var (context, enumType) = Reachable()[pair];
        var names = Enum.GetValues(enumType).Cast<object>()
            .Select(value => JsonSerializer.Serialize(value, enumType, context.Options).Trim('"'))
            .ToList();
        var first = names[0];
        var last = names[^1];
        var spaced = () => JsonSerializer.Deserialize($"\"{first}, {last}\"", enumType, context.Options);
        var tight = () => JsonSerializer.Deserialize($"\"{first},{last}\"", enumType, context.Options);
        var repeated = () => JsonSerializer.Deserialize($"\"{first}, {first}\"", enumType, context.Options);
        var upper = () => JsonSerializer.Deserialize($"\"{first.ToUpperInvariant()}\"", enumType, context.Options);
        var lower = () => JsonSerializer.Deserialize($"\"{first.ToLowerInvariant()}\"", enumType, context.Options);
        var padded = () => JsonSerializer.Deserialize($"\" {first}\"", enumType, context.Options);
        var accepted = names.Select(name => JsonSerializer.Deserialize($"\"{name}\"", enumType, context.Options)).ToList();

        names.Count.Should().BeGreaterThan(1);
        accepted.Should().Equal(Enum.GetValues(enumType).Cast<object>());
        spaced.Should().Throw<JsonException>();
        tight.Should().Throw<JsonException>();
        repeated.Should().Throw<JsonException>();
        padded.Should().Throw<JsonException>();
        (string.Equals(first, first.ToUpperInvariant(), StringComparison.Ordinal) ? lower : upper).Should().Throw<JsonException>();
    }

    private static Dictionary<string, (JsonSerializerContext Context, Type Enum)> Reachable()
    {
        var protocol = typeof(PoolPluginJson).Assembly;
        var result = new Dictionary<string, (JsonSerializerContext, Type)>();
        foreach (var contextType in protocol.GetTypes().Where(type => typeof(JsonSerializerContext).IsAssignableFrom(type) && !type.IsAbstract))
        {
            var context = (JsonSerializerContext)contextType.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
            var seen = new HashSet<Type>();
            foreach (var data in contextType.GetCustomAttributesData().Where(data => data.AttributeType == typeof(JsonSerializableAttribute)))
            {
                Walk((Type)data.ConstructorArguments[0].Value!, seen);
            }

            foreach (var enumType in seen.Where(IsStringEnum))
            {
                result[$"{contextType.Name}/{enumType.Name}"] = (context, enumType);
            }
        }

        return result;
    }

    private static bool IsStringEnum(Type type) =>
        type.IsEnum && type.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType is { } converter
        && (converter.Name == "JsonStringEnumConverter" || converter.Name.EndsWith("StringEnumConverter`1", StringComparison.Ordinal));

    private static void Walk(Type type, HashSet<Type> seen)
    {
        foreach (var inner in Unwrap(type))
        {
            if (inner.Namespace?.StartsWith("Reeve.", StringComparison.Ordinal) != true || !seen.Add(inner) || inner.IsEnum)
            {
                continue;
            }

            foreach (var property in inner.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Walk(property.PropertyType, seen);
            }

            if (inner.IsAbstract)
            {
                foreach (var derived in inner.Assembly.GetTypes().Where(candidate => candidate != inner && inner.IsAssignableFrom(candidate)))
                {
                    Walk(derived, seen);
                }
            }
        }
    }

    private static IEnumerable<Type> Unwrap(Type type)
    {
        if (type.IsArray)
        {
            return Unwrap(type.GetElementType()!);
        }

        if (type.IsGenericType)
        {
            return type.GetGenericArguments().SelectMany(Unwrap).Append(type);
        }

        return [Nullable.GetUnderlyingType(type) ?? type];
    }
}
