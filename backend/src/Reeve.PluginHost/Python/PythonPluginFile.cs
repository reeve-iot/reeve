using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Python;

internal sealed record PythonPluginContent(string? Python);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PythonPluginContent))]
internal sealed partial class PythonPluginJson : JsonSerializerContext;

internal static class PythonPluginFile
{
    public const string FileName = "reeve-python.json";

    public static async Task<string?> HomeForAsync(string buildDirectory, PythonRuntime? python, CancellationToken cancellationToken)
    {
        var path = Path.Combine(buildDirectory, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var needed = Read(path);
        if (python is null)
        {
            throw Unfit(needed, "this pool has no Python");
        }

        try
        {
            var installed = await python.ForPluginAsync(cancellationToken).ConfigureAwait(false);
            return needed.Accepts(installed.Version) ? installed.Home : throw Unfit(needed, $"this pool has Python {installed.Version}");
        }
        catch (PythonInstallException exception)
        {
            throw new PoolCallException(PoolCallCodes.HandlerFailed, exception.Message, innerException: exception);
        }
    }

    private static PythonNeed Read(string path)
    {
        try
        {
            if (PythonNeed.Parse(JsonSerializer.Deserialize(File.ReadAllBytes(path), PythonPluginJson.Default.PythonPluginContent)?.Python) is { } needed)
            {
                return needed;
            }
        }
        catch (JsonException)
        {
        }

        throw NotLoadable($"{FileName} of the plugin has to name the Python it needs, as \"3.14\" or \">=3.14\".");
    }

    private static PoolCallException Unfit(PythonNeed needed, string offered) =>
        NotLoadable($"The plugin needs {needed}, but {offered}. Choose {needed} in the settings of the pool, or assign the plugin to a pool that has it.");

    private static PoolCallException NotLoadable(string text) => new(PluginCallCodes.AssemblyNotLoadable, text);
}
