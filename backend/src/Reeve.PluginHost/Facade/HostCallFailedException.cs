namespace Reeve.PluginHost.Facade;

internal sealed class HostCallFailedException(string target, string code, string message, IReadOnlyDictionary<string, string> data)
    : Exception($"The host call {target} failed ({code}): {message}")
{
    public string Code { get; } = code;

    public new IReadOnlyDictionary<string, string> Data { get; } = data;
}
