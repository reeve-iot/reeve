using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal static class LastError
{
    [ThreadStatic]
    private static NativeError? current;

    public static NativeError? Current => current;

    public static int Set(Exception exception)
    {
        current = NativeFailures.Of(exception);
        return NativeFailures.StatusOf(exception);
    }
}
