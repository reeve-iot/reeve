namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private Task<string>? StorageAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        _ => null,
    };
}
