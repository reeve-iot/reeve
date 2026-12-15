using Reeve.Application.Automations;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledInputTypes
{
    private const string DeviceAtom = "Device";

    public static Dictionary<string, string> Of(IReadOnlyDictionary<string, ClosedPortType> types, IEnumerable<string> inputs)
    {
        var declared = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            if (types.TryGetValue(input, out var type))
            {
                declared[input] = OnWire(type.Term).ToString();
            }
        }

        return declared;
    }

    private static PortTerm OnWire(PortTerm term) =>
        term.Kind switch
        {
            PortTermKind.Atom when DeviceSubtypes.IsDeviceTerm(term.Name) => PortTerm.Atom(DeviceAtom, term.IsNullable),
            PortTermKind.Constructor when term.IsCollection => PortTerm.CollectionOf(OnWire(term.Arguments[0]), term.IsNullable),
            PortTermKind.Constructor when term.IsMap => PortTerm.MapOf(OnWire(term.Arguments[^1]), term.IsNullable),
            _ => term,
        };
}
