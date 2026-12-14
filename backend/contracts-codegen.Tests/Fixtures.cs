using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts;
using Reeve.Contracts.Validation;
using Reeve.ContractsCodegen.Zod;

namespace ContractsCodegen.Tests.Fixtures;

internal sealed class TestArea(string name, Action<AreaBuilder> define) : ContractArea
{
    public override string Name => name;

    public override void Define(AreaBuilder area) => define(area);
}

public sealed record Scalars(
    string Text,
    bool Flag,
    Guid Id,
    DateTimeOffset At,
    DateOnly Day,
    TimeOnly Clock,
    TimeSpan Span,
    int Int32,
    long Int64,
    short Int16,
    byte Octet,
    double Real,
    float Single,
    decimal Money);

public sealed record Nullables(string? Text, int? Count, Guid? Id, Leaf? Leaf, DateTimeOffset? At);

public sealed record Leaf(string Name);

public sealed record Page<T>(IReadOnlyList<T> Items, T Single, T? Picked)
    where T : notnull;

public sealed record LeafDto(string Name);

public sealed record Renamed([property: JsonPropertyName("custom_name")] string Value, string PascalCase);

public sealed record Ignored(string Kept)
{
    [JsonIgnore]
    public string Hidden { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sometimes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Counted { get; init; }
}

public sealed record Collections(
    IReadOnlyList<string> List,
    string[] Array,
    IReadOnlyList<string?> NullableItems,
    IReadOnlyList<Leaf>? NullableList,
    IReadOnlyDictionary<string, int> Map,
    IReadOnlyDictionary<string, string?> NullableValues);

public sealed record Untyped(JsonElement Element, object Anything, object? MaybeAnything);

[JsonConverter(typeof(JsonStringEnumConverter<Colour>))]
public enum Colour
{
    Red,
    [JsonStringEnumMemberName("deep-blue")]
    DeepBlue,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum Shade
{
    Light,
    Dark,
}

public enum Priority
{
    Low = 0,
    High = 5,
}

[JsonConverter(typeof(UnknownTolerantEnumConverter<Phase>))]
public enum Phase
{
    Unknown,
    Running,
}

[Flags]
public enum Permissions
{
    None = 0,
    Read = 1,
    Write = 2,
}

public sealed record Enums(Colour Colour, Shade Shade, Priority Priority, Phase Phase, Colour? MaybeColour);

public sealed record FlagsHolder(Permissions Permissions);

public sealed class CustomConvertedJsonConverter : JsonConverter<Wrapped>
{
    public override Wrapped Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new() { Value = reader.GetString() ?? "" };

    public override void Write(Utf8JsonWriter writer, Wrapped value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value);

    public override Wrapped ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new() { Value = reader.GetString() ?? "" };

    public override void WriteAsPropertyName(Utf8JsonWriter writer, Wrapped value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.Value);
}

[JsonConverter(typeof(CustomConvertedJsonConverter))]
public sealed class Wrapped
{
    public string Value { get; init; } = "";
}

public sealed record UsesWrapped(Wrapped Wrapped);

public sealed record WrappedKeyed(IReadOnlyDictionary<Wrapped, int> Map);

[JsonPolymorphic]
[JsonDerivedType(typeof(Circle), "circle")]
public abstract record Shape;

public sealed record Circle(double Radius) : Shape;

public sealed record UsesShape(Shape Shape);

public abstract record AbstractBase(string Name);

public sealed record UsesAbstract(AbstractBase Base);

public sealed record UsesDateTime(DateTime At);

public sealed record GuidKeyed(IReadOnlyDictionary<Guid, string> Map);

public sealed record WithExtensionData(string Name)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

public static class LampStates
{
    public const string On = "on";
    public const string Off = "off";
}

public sealed record Lamp(string State, IReadOnlyList<string> History, string? Previous);

public sealed record Overridden(Colour Colour, int Count, string? Label, bool Enabled);

public sealed record OverriddenCollections(IReadOnlyList<string> Tags, IReadOnlyDictionary<string, int> Counts, IReadOnlyList<string>? Aliases, string Name);

public sealed record TreeNode(string Name, IReadOnlyList<TreeNode> Children, TreeNode? Parent);

public sealed record Outer(Middle Middle);

public sealed record Middle(Inner Inner);

public sealed record Inner(string Value);

public sealed record Shared(string Value);

public sealed record UsesSharedA(Shared Shared);

public sealed record UsesSharedB(Shared Shared);

public sealed record OwnedDetail(string Value);

public sealed record OwnedRoot(OwnedDetail Detail);

public sealed record UsesOwnedDetail(OwnedDetail Detail);

public sealed record UsesOwnedRoot(OwnedRoot Root);

public sealed record CycleA(CycleB B);

public sealed record CycleB(CycleA? A);

public sealed record Bounded(
    [StringLength(10, MinimumLength = 2)] string Name,
    [Required] string Code,
    [Required(AllowEmptyStrings = true)] string Loose,
    [Required] Guid? Owner,
    [NoControlCharacters] string Plain,
    [NoControlCharacters(AllowLineBreaks = true)] string Multiline,
    [Range(1, 10)] int Count,
    [Range(0.5, 2.5, MinimumIsExclusive = true, MaximumIsExclusive = true)] double Ratio,
    [RegularExpression("[a-z]+/x")] string Slug,
    [MinLength(1)] [MaxLength(3)] IReadOnlyList<string> Tags,
    [MaxItems(5)] IReadOnlyList<Guid> Ids,
    [MaxLength(4)] string Short,
    [StringLength(5)] string? Note = null);

public sealed record BoundedInner([StringLength(3)] string Code);

public sealed record BoundedOuter(IReadOnlyList<BoundedInner> Items);

public sealed record EmailRequest([EmailAddress] string Email);

public sealed record MisplacedBound([StringLength(3)] int Number);

public sealed class OptionalRequest
{
    public required string Name { get; init; }

    public string? Comment { get; init; }

    [JsonRequired]
    public int Version { get; init; }
}

public sealed record DefaultedRequest(string Name, string? Nickname, bool Flag, string? Comment = null, int Count = 0);

public sealed record DefaultedResponse(string Name, string? Comment = null);

public sealed record BothWays([StringLength(3)] string Code);

public sealed record BothWaysResponse(BothWays Value);

public sealed record BothWaysRequest(BothWays Value);

public sealed record EmptyRecord;
