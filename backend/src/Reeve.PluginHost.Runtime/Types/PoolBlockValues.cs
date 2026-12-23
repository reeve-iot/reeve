using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Household;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Types;

internal static class PoolBlockValues
{
    private const string DeviceSuffix = "Device";
    private const string TypedPorts = "The collections of a block input are closed over the types its port names.";

    public static Dictionary<string, object?> ReadInputs(
        IWorkflowBlockFactory factory, IReadOnlyDictionary<string, JsonElement> inputs, IReadOnlyDictionary<string, string>? inputTypes)
    {
        var ports = new Dictionary<string, PortTerm>(StringComparer.Ordinal);
        foreach (var (name, declaration) in inputTypes ?? new Dictionary<string, string>())
        {
            ports[name] = PortTerm.Parse(declaration, PortTermGrammar.Declaration);
        }

        foreach (var port in factory.Inputs)
        {
            if (port.Type.IsDefault)
            {
                continue;
            }

            var term = PortTerm.Parse(port.Type.Name, PortTermGrammar.Declaration);

            ports.TryAdd(port.Name, term);
        }

        var read = new Dictionary<string, object?>(inputs.Count, StringComparer.Ordinal);
        foreach (var (name, value) in inputs)
        {
            read[name] = ports.TryGetValue(name, out var term) ? Read(name, term, value) : PoolJsonValues.ToClr(value);
        }

        return read;
    }

    private static object? Read(string port, PortTerm term, JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return term.IsNullable ? null : throw Invalid(port, term);
        }

        if (term.Kind == PortTermKind.Atom)
        {
            return ReadAtom(port, term, value);
        }

        if (term.Kind == PortTermKind.Constructor && term.IsCollection)
        {
            return value.ValueKind == JsonValueKind.Array ? ReadList(port, term.Arguments[0], value) : throw Invalid(port, term);
        }

        if (term.Kind == PortTermKind.Constructor && term.IsMap)
        {
            return value.ValueKind == JsonValueKind.Object ? ReadMap(port, term.Arguments[^1], value) : throw Invalid(port, term);
        }

        return PoolJsonValues.ToClr(value);
    }

    private static object? ReadAtom(string port, PortTerm term, JsonElement value)
    {
        switch (AtomOf(term))
        {
            case Atom.String:
                return value.ValueKind == JsonValueKind.String ? value.GetString() : throw Invalid(port, term);
            case Atom.Number:
                return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : throw Invalid(port, term);
            case Atom.Int:
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var integral) ? integral : throw Invalid(port, term);
            case Atom.Boolean:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Invalid(port, term);
            case Atom.DateTime:
                return ReadInstant(port, term, value);
            case Atom.Json:
                return value.Clone();
            case Atom.Device:
                return ReadReference(port, term, value, BlockReferenceJson.Default.DeviceRef);
            case Atom.Room:
                return ReadReference(port, term, value, BlockReferenceJson.Default.RoomRef);
            case Atom.Scene:
                return value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var scene) ? scene : throw Invalid(port, term);
            default:
                return PoolJsonValues.ToClr(value);
        }
    }

    private static T ReadReference<T>(string port, PortTerm term, JsonElement value, JsonTypeInfo<T> info)
        where T : class
    {
        try
        {
            return value.Deserialize(info) ?? throw Invalid(port, term);
        }
        catch (JsonException)
        {
            throw Invalid(port, term);
        }
    }

    private static DateTimeOffset ReadInstant(string port, PortTerm term, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || !HasOffset(value.GetString()!) || !value.TryGetDateTimeOffset(out var instant))
        {
            throw Invalid(port, term);
        }

        return instant;
    }

    private static bool HasOffset(string text)
    {
        if (!text.Contains('T', StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (text.EndsWith('Z') || text.EndsWith('z'))
        {
            return true;
        }

        return text.Length > 6 && (text[^6] is '+' or '-') && text[^3] == ':';
    }

    private static IList ReadList(string port, PortTerm element, JsonElement value)
    {
        var list = RuntimeFeature.IsDynamicCodeSupported ? TypedList(element) : new List<object?>();
        foreach (var item in value.EnumerateArray())
        {
            list.Add(Read(port, element, item));
        }

        return list;
    }

    private static IDictionary ReadMap(string port, PortTerm element, JsonElement value)
    {
        var map = RuntimeFeature.IsDynamicCodeSupported ? TypedMap(element) : new Dictionary<string, object?>();
        foreach (var member in value.EnumerateObject())
        {
            map[member.Name] = Read(port, element, member.Value);
        }

        return map;
    }

    [RequiresDynamicCode(TypedPorts)]
    private static IList TypedList(PortTerm element) =>
        (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ClrOf(element)))!;

    [RequiresDynamicCode(TypedPorts)]
    private static IDictionary TypedMap(PortTerm element) =>
        (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), ClrOf(element)))!;

    [RequiresDynamicCode(TypedPorts)]
    private static Type ClrOf(PortTerm term)
    {
        var clr = term.Kind switch
        {
            PortTermKind.Atom => AtomOf(term) switch
            {
                Atom.String => typeof(string),
                Atom.Number => typeof(double),
                Atom.Int => typeof(long),
                Atom.Boolean => typeof(bool),
                Atom.DateTime => typeof(DateTimeOffset),
                Atom.Json => typeof(JsonElement),
                Atom.Device => typeof(DeviceRef),
                Atom.Room => typeof(RoomRef),
                Atom.Scene => typeof(Guid),
                _ => typeof(object),
            },
            PortTermKind.Constructor when term.IsCollection => typeof(List<>).MakeGenericType(ClrOf(term.Arguments[0])),
            PortTermKind.Constructor when term.IsMap => typeof(Dictionary<,>).MakeGenericType(typeof(string), ClrOf(term.Arguments[^1])),
            _ => typeof(object),
        };
        return term.IsNullable && clr.IsValueType ? typeof(Nullable<>).MakeGenericType(clr) : clr;
    }

    private static Atom AtomOf(PortTerm term) =>
        IsDeviceSubtype(term.Name) ? Atom.Device : term.Name.ToUpperInvariant() switch
        {
            "STRING" => Atom.String,
            "NUMBER" => Atom.Number,
            "INT" => Atom.Int,
            "BOOLEAN" => Atom.Boolean,
            "DATETIME" => Atom.DateTime,
            "JSON" => Atom.Json,
            "DEVICE" => Atom.Device,
            "ROOM" => Atom.Room,
            "SCENE" => Atom.Scene,
            _ => Atom.Host,
        };

    private static bool IsDeviceSubtype(string name) =>
        name.Length > DeviceSuffix.Length
        && name.EndsWith(DeviceSuffix, StringComparison.Ordinal)
        && name[..^DeviceSuffix.Length].All(char.IsLetter)
        && Enum.TryParse<DeviceType>(name[..^DeviceSuffix.Length], out var type)
        && type != DeviceType.Unknown;

    private static PoolCallException Invalid(string port, PortTerm term) =>
        new(PluginCallCodes.PluginArgumentInvalid, $"The input '{port}' does not hold a value of its declared type {term}.");

    private enum Atom
    {
        Host,
        String,
        Number,
        Int,
        Boolean,
        DateTime,
        Json,
        Device,
        Room,
        Scene,
    }
}
