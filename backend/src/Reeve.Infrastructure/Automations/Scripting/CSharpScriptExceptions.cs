using Microsoft.CodeAnalysis;

namespace Reeve.Infrastructure.Automations.Scripting;

public class CSharpScriptException : Exception
{
    public CSharpScriptException(string message) : base(message) { }
    public CSharpScriptException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class CSharpScriptCompilationException : CSharpScriptException
{
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public CSharpScriptCompilationException(IReadOnlyList<Diagnostic> diagnostics)
        : base($"Script compilation failed with {diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} errors. First error: {diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error)?.GetMessage()}")
    {
        Diagnostics = diagnostics;
    }
}

public sealed class CSharpScriptExecutionException : CSharpScriptException
{
    public CSharpScriptExecutionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
