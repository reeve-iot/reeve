using System.Text.Json;
using Reeve.PluginHost.Instances;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class NativeFailure(string code, string message, JsonElement? details = null) : Exception(message), INamedFailure
{
    public string Name { get; } = code;

    public bool IsNameGeneral => Name == NativeErrorCodes.Failed;

    public NativeError Error => new(Name, Message, details);

    public static NativeFailure With<TDetails>(string code, string message, TDetails details) =>
        new(code, message, JsonSerializer.SerializeToElement(details, NativeJson.Info<TDetails>()));

    public static T Reading<T>(string? json, string question)
        where T : class
    {
        try
        {
            return NativeJson.Read<T>(json);
        }
        catch (JsonException exception)
        {
            throw new NativeFailure(NativeErrorCodes.InvalidJson, $"The plugin's answer {question} cannot be read: {exception.Message}");
        }
    }

    public static NativeFailure ServiceUnavailable(string service) =>
        new(NativeErrorCodes.ServiceUnavailable, $"The service '{service}' does not exist for this plugin.");
}
