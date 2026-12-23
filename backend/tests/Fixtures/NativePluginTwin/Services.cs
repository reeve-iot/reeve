namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private Task<string>? ServiceAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        _ => null,
    };
}
