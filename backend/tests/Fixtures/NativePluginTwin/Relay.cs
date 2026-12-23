using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginNative;

namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private async Task<HttpEndpointResponse> RelayAsync(string operation, string request, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>();
        try
        {
            var answer = DeviceAsync(operation, request, cancellationToken)
                ?? StorageAsync(operation, request, cancellationToken)
                ?? ServiceAsync(operation, request, cancellationToken)
                ?? throw new NotImplementedException(operation);
            return new HttpEndpointResponse(200, headers, await answer);
        }
        catch (Exception exception) when (exception is not NotImplementedException)
        {
            return new HttpEndpointResponse(500, headers, $"{CodeOf(exception)}: {exception.Message}");
        }
    }

    private T Service<T>(string name)
        where T : class => host.TryGet<T>() ?? throw new ServiceMissingException(name);

    private static async Task<string> AnswerAsync<T>(Task<T> work) => Sorted(JsonNode.Parse(NativeJson.Write(await work)))!.ToJsonString(Readable);

    private static async Task<string> AnswerAsync(Task work)
    {
        await work;
        return "{}";
    }

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject members => new JsonObject(members.OrderBy(member => member.Key, StringComparer.Ordinal).Select(member => KeyValuePair.Create(member.Key, Sorted(member.Value)))),
        JsonArray items => new JsonArray([.. items.Select(Sorted)]),
        _ => node?.DeepClone(),
    };

    private static string CodeOf(Exception exception) => exception switch
    {
        ServiceMissingException => NativeErrorCodes.ServiceUnavailable,
        PluginPermissionDeniedException => NativeErrorCodes.PermissionDenied,
        PluginHolderUnavailableException => NativeErrorCodes.ConnectionUnavailable,
        PluginHolderCallUnconfirmedException => NativeErrorCodes.ConnectionUnconfirmed,
        PluginHolderCallFailedException => NativeErrorCodes.ConnectionFailed,
        ObjectStorageMigrationInProgressException => NativeErrorCodes.StorageMigrating,
        ObjectStorageUnavailableException => NativeErrorCodes.StorageUnavailable,
        CryptographicException => NativeErrorCodes.CryptographyFailed,
        NotSupportedException => NativeErrorCodes.NotSupported,
        ArgumentException => NativeErrorCodes.InvalidArgument,
        InvalidOperationException => NativeErrorCodes.InvalidOperation,
        TimeoutException => NativeErrorCodes.Timeout,
        _ => NativeErrorCodes.Failed,
    };

    private sealed class ServiceMissingException(string name) : Exception($"The service '{name}' does not exist for this plugin.");
}
