using Microsoft.Extensions.Logging;

namespace Reeve.PluginAbstractions;

public sealed class CSharpScriptContext
{
    public required IReadOnlyDictionary<string, object?> Input { get; init; }
    public required IDictionary<string, object?> Output { get; init; }
    public required ILogger Logger { get; init; }
    public required CancellationToken CancellationToken { get; init; }

    /// <summary>The curated host facade a script may use. It replaces the raw <see cref="IServiceProvider"/>,
    /// so a script cannot reach the DI container, the <c>DbContext</c>, or plugin internals.</summary>
    public required IScriptHostServices Host { get; init; }
}
