using Reeve.PluginHost.Protocol.Python;

namespace Reeve.Infrastructure.Applications;

public static class PluginPoolParameterRules
{
    public const string PythonSourceParameter = "pythonSource";

    public static string? Refusal(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return PythonMirror.TryRead(values.GetValueOrDefault(PythonSourceParameter), out _)
            ? null
            : $"The Python download address of the pool {PythonMirror.Rule}.";
    }
}
