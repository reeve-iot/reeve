using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts;

namespace Reeve.ContractsCodegen.Zod;

internal static class HostJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            AllowDuplicateProperties = false,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }
}

internal enum PrimitiveKind
{
    String,
    Integer,
    Number,
    Other,
}

internal abstract record TsExpr;

internal sealed record PrimitiveExpr(string Code, PrimitiveKind Kind, string? Import = null) : TsExpr;

internal sealed record UnknownExpr : TsExpr;

internal sealed record RefExpr(Type Type) : TsExpr;

internal sealed record ArrayExpr(TsExpr Element) : TsExpr;

internal sealed record RecordExpr(TsExpr Value, TsExpr? Key = null) : TsExpr;

internal sealed record NullableExpr(TsExpr Inner) : TsExpr;

internal enum EnumKind
{
    String,
    Numeric,
    Tolerant,
}

internal enum IgnoreKind
{
    None,
    WhenWriting,
    WhenReading,
}

internal sealed record MemberShape(
    string JsonName,
    string ClrName,
    Type ClrType,
    TsExpr Expr,
    IgnoreKind Ignore,
    bool IsRequired,
    bool HasParameter,
    bool ParameterHasDefault,
    IReadOnlyList<ICustomAttributeProvider> AttributeSources);

internal sealed class TypeAnalysis(IReadOnlyDictionary<Type, HandWrittenSchema> handWritten)
{
    private static readonly Assembly SerializerAssembly = typeof(JsonSerializer).Assembly;
    private readonly NullabilityInfoContext nullability = new();
    private readonly Dictionary<Type, IReadOnlyList<MemberShape>> objects = [];
    private readonly Dictionary<Type, EnumKind> enums = [];

    public HashSet<Type> UsedHandWritten { get; } = [];

    public IReadOnlyList<MemberShape> Members(Type type)
    {
        if (objects.TryGetValue(type, out var cached))
        {
            return cached;
        }

        var info = TypeInfo(type, type.Name);
        var members = new List<MemberShape>();
        foreach (var property in info.Properties)
        {
            if (BuildMember(type, property) is { } shape)
            {
                members.Add(shape);
            }
        }

        objects[type] = members;
        return members;
    }

    private MemberShape? BuildMember(Type type, JsonPropertyInfo property)
    {
        var member = property.AttributeProvider as MemberInfo
            ?? throw new ContractsCodegenException($"{type.Name}.{property.Name}: the serializer reports no CLR member");
        var where = $"{type.Name}.{member.Name}";
        var ignore = member.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition;
        if (ignore == JsonIgnoreCondition.Always || property.Get is null)
        {
            return null;
        }

        if (property.IsExtensionData)
        {
            throw new ContractsCodegenException($"{where}: [JsonExtensionData] has no zod mapping");
        }

        if (property.CustomConverter is not null)
        {
            throw new ContractsCodegenException(
                $"{where}: a member-level [JsonConverter] ({property.CustomConverter.GetType().Name}) is not supported; put it on the type");
        }

        var memberNullability = member switch
        {
            PropertyInfo p => nullability.Create(p),
            FieldInfo f => nullability.Create(f),
            _ => throw new ContractsCodegenException($"{where}: unsupported member kind {member.MemberType}"),
        };
        var parameter = property.AssociatedParameter;
        var sources = new List<ICustomAttributeProvider> { member };
        if (parameter?.AttributeProvider is { } parameterAttributes)
        {
            sources.Add(parameterAttributes);
        }

        return new MemberShape(
            property.Name,
            member.Name,
            property.PropertyType,
            Map(property.PropertyType, memberNullability, where),
            ignore switch
            {
                JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault => IgnoreKind.WhenWriting,
                JsonIgnoreCondition.WhenReading => IgnoreKind.WhenReading,
                _ => IgnoreKind.None,
            },
            property.IsRequired,
            parameter is not null,
            parameter?.HasDefaultValue == true,
            sources);
    }

    public EnumKind EnumKindOf(Type type)
    {
        if (enums.TryGetValue(type, out var kind))
        {
            return kind;
        }

        if (type.IsDefined(typeof(FlagsAttribute)))
        {
            throw new ContractsCodegenException($"{type.Name} is a [Flags] enum, which has no zod mapping");
        }

        if (EnumFields(type).Count == 0)
        {
            throw new ContractsCodegenException($"{type.Name} declares no members");
        }

        var converter = type.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType;
        kind = converter switch
        {
            null => EnumKind.Numeric,
            _ when converter == typeof(JsonStringEnumConverter) => EnumKind.String,
            { IsGenericType: true } when converter.GetGenericTypeDefinition() == typeof(JsonStringEnumConverter<>) => EnumKind.String,
            { IsGenericType: true } when converter.GetGenericTypeDefinition() == typeof(UnknownTolerantEnumConverter<>) => EnumKind.Tolerant,
            _ => throw new ContractsCodegenException(
                $"{type.Name} uses the custom converter {converter.Name}: register a hand-written schema for it in its area"),
        };
        enums[type] = kind;
        return kind;
    }

    public static IReadOnlyList<FieldInfo> EnumFields(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static).OrderBy(field => field.MetadataToken).ToList();

    public static IReadOnlyList<string> WireNames(Type type, EnumKind kind) =>
        EnumFields(type)
            .Select(field => kind == EnumKind.String
                ? field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name ?? field.Name
                : field.Name)
            .ToList();

    public static IReadOnlyList<string> ConstantValues(Type type)
    {
        var values = type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .OrderBy(field => field.MetadataToken)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();
        if (values.Count == 0)
        {
            throw new ContractsCodegenException($"{type.Name} declares no public const string, so it cannot bind a member");
        }

        return values;
    }

    public TsExpr Classify(Type type, string where) => MapNonNull(type, null, where);

    private TsExpr Map(Type type, NullabilityInfo? info, string where)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return new NullableExpr(MapNonNull(underlying, info?.GenericTypeArguments.FirstOrDefault(), where));
        }

        var mapped = MapNonNull(type, info, where);
        return !type.IsValueType && info?.ReadState == NullabilityState.Nullable && mapped is not UnknownExpr
            ? new NullableExpr(mapped)
            : mapped;
    }

    private TsExpr MapNonNull(Type type, NullabilityInfo? info, string where)
    {
        if (handWritten.ContainsKey(type))
        {
            UsedHandWritten.Add(type);
            return new RefExpr(type);
        }

        if (Primitive(type) is { } primitive)
        {
            return primitive;
        }

        if (type == typeof(object) || type == typeof(JsonElement) || type == typeof(JsonNode))
        {
            return new UnknownExpr();
        }

        if (type.IsEnum)
        {
            EnumKindOf(type);
            return new RefExpr(type);
        }

        var typeInfo = TypeInfo(type, where);
        if (typeInfo.PolymorphismOptions is not null || type.IsDefined(typeof(JsonPolymorphicAttribute), inherit: false))
        {
            throw new ContractsCodegenException($"{where}: {type.Name} is polymorphic, which has no zod mapping");
        }

        if (typeInfo.Converter.GetType().Assembly != SerializerAssembly)
        {
            throw new ContractsCodegenException(
                $"{where}: {type.Name} uses the custom converter {typeInfo.Converter.GetType().Name}: register a hand-written schema for it in its area");
        }

        switch (typeInfo.Kind)
        {
            case JsonTypeInfoKind.Enumerable:
                var elementInfo = info?.ElementType ?? (info?.GenericTypeArguments.Length == 1 ? info.GenericTypeArguments[0] : null);
                return new ArrayExpr(Map(typeInfo.ElementType!, elementInfo, where));
            case JsonTypeInfoKind.Dictionary:
                var valueInfo = info?.GenericTypeArguments.Length == 2 ? info.GenericTypeArguments[1] : null;
                return new RecordExpr(Map(typeInfo.ElementType!, valueInfo, where), DictionaryKey(typeInfo.KeyType!, where));
            case JsonTypeInfoKind.Object when type.IsAbstract || type.IsInterface:
                throw new ContractsCodegenException($"{where}: {type.Name} is abstract, which has no zod mapping");
            case JsonTypeInfoKind.Object:
                return new RefExpr(type);
            default:
                throw new ContractsCodegenException($"{where}: {type.FullName} has no zod mapping");
        }
    }

    private RefExpr? DictionaryKey(Type keyType, string where)
    {
        if (keyType == typeof(string))
        {
            return null;
        }

        if (!handWritten.ContainsKey(keyType))
        {
            throw new ContractsCodegenException(
                $"{where}: a dictionary key of type {keyType.Name} has no zod mapping; key it by string or register a hand-written schema for {keyType.Name}");
        }

        UsedHandWritten.Add(keyType);
        return new RefExpr(keyType);
    }

    private static JsonTypeInfo TypeInfo(Type type, string where)
    {
        try
        {
            return HostJson.Options.GetTypeInfo(type);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            throw new ContractsCodegenException($"{where}: the serializer cannot describe {type.Name}: {ex.Message}");
        }
    }

    private static PrimitiveExpr? Primitive(Type type)
    {
        if (type == typeof(string)) return new PrimitiveExpr("z.string()", PrimitiveKind.String);
        if (type == typeof(bool)) return new PrimitiveExpr("z.boolean()", PrimitiveKind.Other);
        if (type == typeof(Guid)) return new PrimitiveExpr("guidSchema", PrimitiveKind.Other, "guidSchema");
        if (type == typeof(DateTimeOffset)) return new PrimitiveExpr("z.iso.datetime({ offset: true })", PrimitiveKind.Other);
        if (type == typeof(DateOnly)) return new PrimitiveExpr("z.iso.date()", PrimitiveKind.Other);
        if (type == typeof(TimeOnly)) return new PrimitiveExpr("z.iso.time()", PrimitiveKind.Other);
        if (type == typeof(TimeSpan)) return new PrimitiveExpr("z.string()", PrimitiveKind.Other);
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
            || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte))
        {
            return new PrimitiveExpr("z.number().int()", PrimitiveKind.Integer);
        }

        if (type == typeof(double) || type == typeof(float) || type == typeof(decimal))
        {
            return new PrimitiveExpr("z.number()", PrimitiveKind.Number);
        }

        return null;
    }
}
