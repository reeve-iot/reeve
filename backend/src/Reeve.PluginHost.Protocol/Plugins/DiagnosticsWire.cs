using System.Text.Json;
using Reeve.PluginAbstractions.Diagnostics;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class DiagnosticsTargets
{
    public const string Collect = "plugin.diagnostics.collect";
    public const string View = "plugin.diagnostics.view";
}

public sealed record DiagnosticsData(IReadOnlyDictionary<string, JsonElement> Values);

public sealed record DiagnosticsViewAnswer(DiagnosticsViewDescriptor? View);
