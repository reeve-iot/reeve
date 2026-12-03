using System.Collections;
using System.Text.Json;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Types;

internal static class PoolBlockValues
{
    public static Dictionary<string, object?> ReadInputs(IWorkflowBlockFactory factory, IReadOnlyDictionary<string, JsonElement> inputs)
    {
        var ports = new Dictionary<string, PortTerm>(StringComparer.Ordinal);
        foreach (var port in factory.Inputs)
        {
            if (port.Type.IsDefault)
            {
                continue;
            }

            if (!PortTerm.TryParse(port.Type.Name, PortTermGrammar.Declaration, out var term, out _))
            {
                throw new PoolCallException(
                    PluginCallCodes.PluginArgumentInvalid,
                    $"The input '{port.Name}' declares the type '{port.Type.Name}', which cannot be read.");
            }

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
            default:
                return PoolJsonValues.ToClr(value);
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
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ClrOf(element)))!;
        foreach (var item in value.EnumerateArray())
        {
            list.Add(Read(port, element, item));
        }

        return list;
    }

    private static IDictionary ReadMap(string port, PortTerm element, JsonElement value)
    {
        var map = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), ClrOf(element)))!;
        foreach (var member in value.EnumerateObject())
        {
            map[member.Name] = Read(port, element, member.Value);
        }

        return map;
    }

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
                _ => typeof(object),
            },
            PortTermKind.Constructor when term.IsCollection => typeof(List<>).MakeGenericType(ClrOf(term.Arguments[0])),
            PortTermKind.Constructor when term.IsMap => typeof(Dictionary<,>).MakeGenericType(typeof(string), ClrOf(term.Arguments[^1])),
            _ => typeof(object),
        };
        return term.IsNullable && clr.IsValueType ? typeof(Nullable<>).MakeGenericType(clr) : clr;
    }

    private static Atom AtomOf(PortTerm term) =>
        term.Name.ToUpperInvariant() switch
        {
            "STRING" => Atom.String,
            "NUMBER" => Atom.Number,
            "INT" => Atom.Int,
            "BOOLEAN" => Atom.Boolean,
            "DATETIME" => Atom.DateTime,
            "JSON" => Atom.Json,
            _ => Atom.Host,
        };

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
    }
}
