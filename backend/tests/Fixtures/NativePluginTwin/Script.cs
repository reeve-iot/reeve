using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;

namespace NativePluginTwin;

public sealed class TwinScriptRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        [new TwinBlockFactory("script.call", TwinPlugin.ScriptAsync)];
}

public sealed partial class TwinPlugin
{
    internal static async Task<IReadOnlyDictionary<string, object?>> ScriptAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var answers = new JsonArray();
        foreach (var call in ((JsonElement)inputs["calls"]!).EnumerateArray())
        {
            try
            {
                var script = context.HostServices!.TryGet<IScriptHostServices>() ?? throw new ServiceMissingException(NativeServices.Script);
                var answer = await ScriptAsync(script, call.GetProperty("operation").GetString()!, call.GetProperty("request").GetRawText());
                answers.Add(new JsonObject { ["answer"] = JsonNode.Parse(answer) });
            }
            catch (Exception exception) when (inputs["raise"] is false && exception is not NotImplementedException)
            {
                answers.Add(new JsonObject { ["details"] = Sorted(ScriptDetailsOf(exception)), ["message"] = exception.Message });
            }
        }

        return new Dictionary<string, object?> { ["answers"] = answers };
    }

    private static Task<string> ScriptAsync(IScriptHostServices script, string operation, string request) =>
        ScriptValuesAsync(script, operation, request) ?? ScriptActionAsync(script, operation, request);

    private static Task<string>? ScriptValuesAsync(IScriptHostServices script, string operation, string request) =>
        operation switch
        {
            "script.devices.get" => AnswerAsync(script.GetDeviceAsync(Read<DeviceIdRequest>(request).DeviceId, CancellationToken.None)),
            "script.devices.list" => ListedAsync(script.ListDevicesAsync(CancellationToken.None), devices => new DeviceListResponse([.. devices])),
            "script.devices.many" => ListedAsync(script.GetDevicesAsync(Read<DeviceIdsRequest>(request).DeviceIds, CancellationToken.None), devices => new DeviceDetailsResponse([.. devices])),
            "script.devices.history" => AnswerAsync(script.GetDeviceHistoryAsync(Read<DeviceHistoryRequest>(request).DeviceId, Read<DeviceHistoryRequest>(request).Filter ?? new(), CancellationToken.None)),
            "script.scenes.list" => ListedAsync(script.GetScenesAsync(CancellationToken.None), scenes => new SceneListResponse([.. scenes])),
            "script.scenes.get" => AnswerAsync(script.GetSceneAsync(Read<SceneIdRequest>(request).SceneId, CancellationToken.None)),
            "script.workflows.list" => ListedAsync(script.ListWorkflowsAsync(CancellationToken.None), workflows => new WorkflowListResponse([.. workflows])),
            "script.workflows.get" => AnswerAsync(script.GetWorkflowAsync(Read<WorkflowIdRequest>(request).WorkflowId, CancellationToken.None)),
            "script.helpers.get" => ListedAsync(script.GetHelperValueAsync(Read<HelperIdRequest>(request).HelperId, CancellationToken.None), helper => new HelperGetResponse(helper)),
            "script.helpers.list" => ListedAsync(script.ListHelpersAsync(Read<HelperListRequest>(request).AttachedToLogicalDeviceId, CancellationToken.None), helpers => new HelperListResponse(helpers)),
            "script.rooms" => ListedAsync(script.ListRoomsAsync(CancellationToken.None), rooms => new RoomListResponse([.. rooms])),
            "script.home" => AnswerAsync(script.GetHomeInfoAsync(CancellationToken.None)),
            _ => null,
        };

    private static Task<string> ScriptActionAsync(IScriptHostServices script, string operation, string request) =>
        operation switch
        {
            "script.devices.control" => AnswerAsync(script.ControlDeviceAsync(Read<DeviceCommandRequest>(request).DeviceId, Read<DeviceCommandRequest>(request).Command, CancellationToken.None)),
            "script.devices.raw_properties" => AnswerAsync(script.SetRawPropertiesAsync(Read<DeviceRawPropertiesRequest>(request).DeviceId, Read<DeviceRawPropertiesRequest>(request).Properties, CancellationToken.None)),
            "script.scenes.activate" => AnswerAsync(script.ActivateSceneAsync(Read<SceneIdRequest>(request).SceneId, CancellationToken.None)),
            "script.workflows.trigger" => AnswerAsync(TriggerAsync(script, Read<WorkflowTriggerRequest>(request))),
            "script.helpers.set" => AnswerAsync(script.SetHelperValueAsync(Read<HelperSetRequest>(request).HelperId, Read<HelperSetRequest>(request).ValueJson, CancellationToken.None)),
            "script.helpers.increment" => AnswerAsync(script.IncrementHelperAsync(Read<HelperIncrementRequest>(request).HelperId, Read<HelperIncrementRequest>(request).Delta, CancellationToken.None)),
            "script.notify" => NotifyAsync(script, Read<NotificationRequest>(request)),
            "script.http_check" => AnswerAsync(CheckAsync(script, Read<HttpCheckRequest>(request).Url)),
            _ => throw new NotImplementedException(operation),
        };

    private static async Task<string> ListedAsync<T, TResponse>(Task<T> work, Func<T, TResponse> response) =>
        await AnswerAsync(Task.FromResult(response(await work)));

    private static Task<string> NotifyAsync(IScriptHostServices script, NotificationRequest request) =>
        AnswerAsync(script.SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId, CancellationToken.None));

    private static async Task<WorkflowTriggerResponse> TriggerAsync(IScriptHostServices script, WorkflowTriggerRequest request)
    {
        var inputs = request.Inputs?.ToDictionary(input => input.Key, input => (object?)input.Value);
        var outputs = await script.TriggerWorkflowAsync(request.WorkflowId, inputs, CancellationToken.None);
        return new WorkflowTriggerResponse(outputs.ToDictionary(output => output.Key, output => JsonSerializer.SerializeToElement(output.Value, JsonSerializerOptions.Web)));
    }

    private static async Task<HttpCheckResponse> CheckAsync(IScriptHostServices script, Uri url)
    {
        try
        {
            using var response = await script.CreateHttpClient().GetAsync(url, CancellationToken.None);
            return new HttpCheckResponse(true);
        }
        catch (HttpRequestException exception) when (exception.InnerException is SocketException)
        {
            return new HttpCheckResponse(true);
        }
        catch (Exception exception) when (exception is PluginEgressNotAllowedException or InvalidOperationException)
        {
            return new HttpCheckResponse(false, exception.Message);
        }
    }

    private static T Read<T>(string request)
        where T : class => NativeJson.Read<T>(request);

    private static JsonNode? ScriptDetailsOf(Exception exception) =>
        exception switch
        {
            WorkflowVersionRefusedException refused => ScriptDetails(new WorkflowRefusedDetails(
                refused.WorkflowId, refused.Reason, new WorkflowRefusedVersion(refused.RefusedWorkflowId, refused.RefusedVersionId, refused.Problems))),
            WorkflowStartRefusedException refused => ScriptDetails(new WorkflowRefusedDetails(refused.WorkflowId, refused.Reason)),
            WorkflowParkedException parked => ScriptDetails(new WorkflowParkedDetails(parked.WorkflowId, parked.ExecutionId)),
            PluginPermissionDeniedException denied => ScriptDetails(new PermissionDeniedDetails(denied.Code, denied.Detail)),
            _ => null,
        };

    private static JsonNode? ScriptDetails<T>(T details) => JsonNode.Parse(NativeJson.Write(details));
}
