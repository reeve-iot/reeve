using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Helpers;

public static class HelperResultTypes
{
    private static readonly IReadOnlyDictionary<string, Type> Scalars = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["Boolean"] = typeof(bool),
        ["Int"] = typeof(long),
        ["Number"] = typeof(double),
        ["String"] = typeof(string),
        ["DateTime"] = typeof(DateTimeOffset),
    };

    public static bool TryParse(string? text, [NotNullWhen(true)] out PortTerm? term)
    {
        term = null;
        if (text is null || !PortTerm.TryParse(text, PortTermGrammar.Document, out var parsed, out _))
            return false;
        var admitted = parsed.Kind switch
        {
            PortTermKind.Atom => Scalars.ContainsKey(parsed.Name),
            PortTermKind.Constructor => parsed.IsCollection
                && parsed.Arguments[0] is { Kind: PortTermKind.Atom } element
                && Scalars.ContainsKey(element.Name),
            _ => false,
        };
        if (admitted)
            term = parsed;
        return admitted;
    }

    public static bool Admits(PortTerm declared, PortTerm result) =>
        result.Kind != PortTermKind.Null
        && (result.Equals(declared) || (declared.IsNullable && result.Equals(declared.WithoutNullable())));

    public static string Mismatch(PortTerm declared, PortTerm result) =>
        $"expression-result-type-mismatch: the expression is {result}, but the helper declares {declared}.";

    public static bool TryRead(string? valueJson, PortTerm declared, out object? value)
    {
        value = null;
        if (valueJson is null)
            return false;
        if (valueJson == "null")
            return declared.IsNullable;

        var core = declared.IsNullable ? declared.WithoutNullable() : declared;
        try
        {
            if (core.IsCollection)
            {
                var element = core.Arguments[0];
                var elementType = Scalars[element.Name];
                if (element.IsNullable && elementType.IsValueType)
                    elementType = typeof(Nullable<>).MakeGenericType(elementType);
                var list = JsonSerializer.Deserialize(valueJson, typeof(List<>).MakeGenericType(elementType));
                if (list is null || (!element.IsNullable && elementType == typeof(string) && ((List<string>)list).Contains(null!)))
                    return false;
                value = list;
                return true;
            }

            var read = JsonSerializer.Deserialize(valueJson, Scalars[core.Name]);
            value = read;
            return read is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
