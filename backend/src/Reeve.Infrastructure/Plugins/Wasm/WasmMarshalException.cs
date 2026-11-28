namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmMarshalException : Exception
{
    public WasmMarshalException(string message)
        : base(message)
    {
    }

    public WasmMarshalException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
