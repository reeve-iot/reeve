using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class WireStringEnumTests
{
    public static TheoryData<string> Pairs => new(Reachable().Keys.OrderBy(name => name));

    [Fact]
    public void The_walk_finds_the_enums_that_are_known_to_travel()
    {
        var names = Reachable().Values.Select(pair => pair.Enum.Name).ToHashSet();

        names.Should().Contain(["FeedKind", "DeviceType", "CapabilityKind", "UnmappedPropertyValueType", "BasicTileVisibility"]);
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
        var names = Enum.GetNames(enumType);
        var spaced = () => JsonSerializer.Deserialize($"\"{names[0]}, {names[^1]}\"", enumType, context.Options);
        var tight = () => JsonSerializer.Deserialize($"\"{names[0]},{names[^1]}\"", enumType, context.Options);
        var repeated = () => JsonSerializer.Deserialize($"\"{names[0]}, {names[0]}\"", enumType, context.Options);

        var otherCase = () => JsonSerializer.Deserialize($"\"{names[0].ToLowerInvariant()}\"", enumType, context.Options);

        names.Length.Should().BeGreaterThan(1);
        otherCase.Should().Throw<JsonException>();
        spaced.Should().Throw<JsonException>();
        tight.Should().Throw<JsonException>();
        repeated.Should().Throw<JsonException>();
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
        type.IsEnum && type.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType?.Name.EndsWith("StringEnumConverter`1", StringComparison.Ordinal) == true;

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
