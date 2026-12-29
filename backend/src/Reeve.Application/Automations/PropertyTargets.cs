using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Application.Serialization;
using ReeveWorkflow.Abstractions;

namespace Reeve.Application.Automations;

[JsonConverter(typeof(PropertyRefJsonConverter))]
public sealed record PropertyRef(Guid DeviceId, string Key);

public sealed record PropertyKeyEntry(string Key, DeviceType DeviceType, CapabilityKind Kind, string Term);

public sealed record ChannelAtom(string Name, DeviceType DeviceType, string Path)
{
    public bool Holds(string key) =>
        CanonicalPropertyKey.TryParse(key, out var path, out _, out _) && string.Equals(path, Path, StringComparison.Ordinal);
}

public sealed class PropertyRefJsonConverter : JsonConverter<PropertyRef>
{
    public override PropertyRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return PropertyTargets.TryRead(document.RootElement, out var target, out var refusal)
            ? target
            : throw new JsonException(refusal);
    }

    public override void Write(Utf8JsonWriter writer, PropertyRef value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString(PropertyTargets.DeviceIdMember, value.DeviceId.ToString("D"));
        writer.WriteString(PropertyTargets.KeyMember, value.Key);
        writer.WriteEndObject();
    }
}

public static class PropertyTargets
{
    public const string ConstructorName = "Property";

    public const string DeviceIdMember = "deviceId";
    public const string KeyMember = "key";

    public const string BooleanTerm = "Boolean";
    public const string NumberTerm = "Number";
    public const string StringTerm = "String";
    public const string TokenSetTerm = "Collection<String>";

    public static IReadOnlyList<ChannelAtom> ChannelAtoms { get; } =
    [
        new("OutletChannel", DeviceType.Outlet, "outlet"),
        new("SwitchChannel", DeviceType.Switch, "switch"),
    ];

    public static IReadOnlyList<string> AllowedArguments { get; } = [BooleanTerm, NumberTerm, StringTerm, TokenSetTerm];

    public static JsonTypeInfo<PropertyRef> JsonTypeInfo { get; } =
        ApplicationJsonContext.Default.PropertyRef;

    private static readonly Dictionary<string, (DeviceType Type, CapabilityKind Kind)> Catalogue =
        CanonicalCapabilityCatalog.All
            .SelectMany(type => type.Value.Select(entry => (entry.Key, Entry: (type.Key, entry.Kind))))
            .ToDictionary(pair => pair.Key, pair => pair.Entry, StringComparer.Ordinal);

    public static IReadOnlyCollection<string> CatalogueKeys => Catalogue.Keys;

    public static bool TryRead(JsonElement json, [NotNullWhen(true)] out PropertyRef? target) =>
        TryRead(json, out target, out _);

    public static bool TryRead(JsonElement json, [NotNullWhen(true)] out PropertyRef? target, [NotNullWhen(false)] out string? refusal)
    {
        target = null;
        if (json.ValueKind != JsonValueKind.Object)
        {
            refusal = $"A property target is an object with '{DeviceIdMember}' and '{KeyMember}', not a JSON {json.ValueKind}.";
            return false;
        }

        Guid? deviceId = null;
        string? key = null;
        foreach (var member in json.EnumerateObject())
        {
            switch (member.Name)
            {
                case DeviceIdMember when deviceId is not null:
                case KeyMember when key is not null:
                    refusal = $"A property target names '{member.Name}' twice.";
                    return false;
                case DeviceIdMember:
                    if (member.Value.ValueKind != JsonValueKind.String
                        || !Guid.TryParseExact(member.Value.GetString(), "D", out var id))
                    {
                        refusal = $"A property target's '{DeviceIdMember}' is a device id string in D format.";
                        return false;
                    }

                    deviceId = id;
                    break;
                case KeyMember:
                    if (member.Value.ValueKind != JsonValueKind.String)
                    {
                        refusal = $"A property target's '{KeyMember}' is a string.";
                        return false;
                    }

                    key = member.Value.GetString()!;
                    break;
                default:
                    refusal = $"A property target has no member '{member.Name}'.";
                    return false;
            }
        }

        if (deviceId is null || key is null)
        {
            refusal = $"A property target needs both '{DeviceIdMember}' and '{KeyMember}'.";
            return false;
        }

        target = new PropertyRef(deviceId.Value, key);
        refusal = null;
        return true;
    }

    public static JsonElement ToJson(PropertyRef target) => JsonSerializer.SerializeToElement(target, JsonTypeInfo);

    public static bool TryResolveKey(string key, [NotNullWhen(true)] out PropertyKeyEntry? entry)
    {
        entry = null;
        if (string.IsNullOrEmpty(key))
            return false;

        if (Catalogue.TryGetValue(key, out var listed))
        {
            if (TermOf(listed.Kind) is not { } term)
                return false;
            entry = new PropertyKeyEntry(key, listed.Type, listed.Kind, term);
            return true;
        }

        if (CanonicalPropertyKey.TryParseMember(key, out var path, out _, out var member)
            && Catalogue.TryGetValue($"{path}.channels", out var channels)
            && channels.Kind == CapabilityKind.Channel
            && TermOf(member.Kind) is { } memberTerm)
        {
            entry = new PropertyKeyEntry(key, channels.Type, member.Kind, memberTerm);
            return true;
        }

        return false;
    }

    public static string? TermOf(CapabilityKind kind) => kind switch
    {
        CapabilityKind.Toggle => BooleanTerm,
        CapabilityKind.Number => NumberTerm,
        CapabilityKind.Enum or CapabilityKind.Text or CapabilityKind.OpenEnum => StringTerm,
        CapabilityKind.TokenSet => TokenSetTerm,
        _ => null,
    };

    public static string PropertyTerm(string argument) => $"{ConstructorName}<{argument}>";

    public static bool TryReadChannelAtom(PortTerm term, [NotNullWhen(true)] out ChannelAtom? channel)
    {
        channel = term is { Kind: PortTermKind.Atom }
            ? ChannelAtoms.FirstOrDefault(atom => string.Equals(atom.Name, term.Name, StringComparison.Ordinal))
            : null;
        return channel is not null;
    }

    private static readonly PortTerm BooleanArgument = PortTerm.Parse(BooleanTerm, PortTermGrammar.Document);

    public static bool TryReadArgument(PortTerm term, [NotNullWhen(true)] out PortTerm? argument)
    {
        if (term is { Kind: PortTermKind.Constructor, Arguments: [var inner] }
            && string.Equals(term.Name, ConstructorName, StringComparison.OrdinalIgnoreCase))
            argument = inner;
        else
            argument = TryReadChannelAtom(term, out _) ? BooleanArgument : null;
        return argument is not null;
    }

    public static bool TryReadArgument(string term, [NotNullWhen(true)] out string? argument)
    {
        argument = PortTerm.TryParse(term, PortTermGrammar.Document, out var parsed, out _)
            && TryReadArgument(parsed, out var inner)
                ? inner.ToString()
                : null;
        return argument is not null;
    }
}

public static class PropertyValues
{
    public static bool TryToClr(CanonicalCapabilityStateValue? value, [NotNullWhen(true)] out object? clr)
    {
        clr = value switch
        {
            { Kind: CapabilityKind.Toggle, Toggle: { } toggle } => toggle,
            { Kind: CapabilityKind.Number, Number: { } number } => number,
            { Kind: CapabilityKind.Enum or CapabilityKind.Text or CapabilityKind.OpenEnum, Text: { } text } => text,
            { Kind: CapabilityKind.TokenSet, Tokens: { } tokens } => new List<string>(tokens),
            _ => null,
        };
        return clr is not null;
    }
}
