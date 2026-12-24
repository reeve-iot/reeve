using System.Text.Json;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class LibraryException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public static LibraryException Argument(string message) =>
        new(NativeStatus.InvalidArgument, NativeErrorCodes.InvalidArgument, message);

    public static LibraryException State(string message) =>
        new(NativeStatus.InvalidState, NativeErrorCodes.InvalidState, message);

    public static LibraryException Internal(string message) =>
        new(NativeStatus.Internal, NativeErrorCodes.Internal, message);

    public static LibraryException HostEnded() =>
        State("The reeve_host is no longer alive.");

    public static T Reading<T>(string name, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (JsonException exception)
        {
            throw new LibraryException(NativeStatus.InvalidJson, NativeErrorCodes.InvalidJson, $"{name} cannot be read: {exception.Message}");
        }
    }
}
