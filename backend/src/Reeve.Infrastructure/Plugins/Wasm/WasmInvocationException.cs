namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmInvocationException : Exception
{
    public WasmInvocationException(string message)
        : base(message)
    {
    }

    public WasmInvocationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public string? ExportName { get; init; }
}
