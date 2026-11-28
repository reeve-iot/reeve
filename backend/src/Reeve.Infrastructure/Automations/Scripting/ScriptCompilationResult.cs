using Microsoft.CodeAnalysis;

namespace Reeve.Infrastructure.Automations.Scripting;

public sealed class ScriptCompilationResult
{
    public bool Success { get; init; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; init; } = Array.Empty<Diagnostic>();
    public string? CodeHash { get; init; }

    internal CompiledScript? Script { get; init; }
}
