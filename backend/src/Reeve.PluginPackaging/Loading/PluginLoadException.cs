namespace Reeve.PluginPackaging.Loading;

public sealed class PluginLoadException(string code, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
}
