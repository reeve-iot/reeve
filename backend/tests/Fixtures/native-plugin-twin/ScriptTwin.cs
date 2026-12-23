using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;

internal static class ScriptTwin
{
    public static async Task<IReadOnlyDictionary<string, object?>> CallAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var script = context.HostServices?.TryGet<IScriptHostServices>() ?? throw new InvalidOperationException("The block is offered no script host.");
        var answers = new JsonArray();
        foreach (var call in ((JsonElement)inputs["calls"]!).EnumerateArray())
        {
            try
            {
                answers.Add(new JsonObject { ["answer"] = await AnswerAsync(script, call.GetProperty("operation").GetString()!, call.GetProperty("request").GetString()!) });
            }
            catch (Exception exception) when (inputs["raise"] is false)
            {
                answers.Add(new JsonObject { ["message"] = exception.Message, ["details"] = DetailsOf(exception) });
            }
        }

        return new Dictionary<string, object?> { ["answers"] = answers };
    }

    private static async Task<string> AnswerAsync(IScriptHostServices script, string operation, string request) =>
        operation switch
        {
            "script.devices.control" => Written(await script.ControlDeviceAsync(Read<DeviceCommandRequest>(request).DeviceId, Read<DeviceCommandRequest>(request).Command)),
            "script.devices.raw_properties" => Written(await script.SetRawPropertiesAsync(Read<DeviceRawPropertiesRequest>(request).DeviceId, Read<DeviceRawPropertiesRequest>(request).Properties)),
            "script.devices.get" => Written(await script.GetDeviceAsync(Read<DeviceIdRequest>(request).DeviceId)),
            "script.devices.list" => Written(new DeviceListResponse([.. await script.ListDevicesAsync()])),
            "script.devices.many" => Written(new DeviceDetailsResponse([.. await script.GetDevicesAsync(Read<DeviceIdsRequest>(request).DeviceIds)])),
            "script.devices.history" => Written(await script.GetDeviceHistoryAsync(Read<DeviceHistoryRequest>(request).DeviceId, Read<DeviceHistoryRequest>(request).Filter ?? new())),
            "script.scenes.activate" => Written(await script.ActivateSceneAsync(Read<SceneIdRequest>(request).SceneId)),
            "script.scenes.list" => Written(new SceneListResponse([.. await script.GetScenesAsync()])),
            "script.scenes.get" => Written(await script.GetSceneAsync(Read<SceneIdRequest>(request).SceneId)),
            "script.workflows.list" => Written(new WorkflowListResponse([.. await script.ListWorkflowsAsync()])),
            "script.workflows.get" => Written(await script.GetWorkflowAsync(Read<WorkflowIdRequest>(request).WorkflowId)),
            "script.workflows.trigger" => Written(new WorkflowTriggerResponse(await OutputsAsync(script, Read<WorkflowTriggerRequest>(request)))),
            "script.helpers.get" => Written(new HelperGetResponse(await script.GetHelperValueAsync(Read<HelperIdRequest>(request).HelperId))),
            "script.helpers.list" => Written(new HelperListResponse(await script.ListHelpersAsync(Read<HelperListRequest>(request).AttachedToLogicalDeviceId))),
            "script.helpers.set" => await DoneAsync(script.SetHelperValueAsync(Read<HelperSetRequest>(request).HelperId, Read<HelperSetRequest>(request).ValueJson)),
            "script.helpers.increment" => await DoneAsync(script.IncrementHelperAsync(Read<HelperIncrementRequest>(request).HelperId, Read<HelperIncrementRequest>(request).Delta)),
            "script.rooms" => Written(new RoomListResponse([.. await script.ListRoomsAsync()])),
            "script.home" => Written(await script.GetHomeInfoAsync()),
            "script.notify" => await NotifyAsync(script, Read<NotificationRequest>(request)),
            "script.clock" => Written(new ClockResponse(script.Time.GetUtcNow())),
            "script.http_check" => await FetchAsync(script, Read<HttpCheckRequest>(request).Url),
            _ => throw new NotSupportedException(operation),
        };

    private static async Task<Dictionary<string, JsonElement>> OutputsAsync(IScriptHostServices script, WorkflowTriggerRequest request)
    {
        var inputs = request.Inputs?.ToDictionary(input => input.Key, input => input.Value.ValueKind == JsonValueKind.Null ? null : (object?)input.Value);
        var outputs = await script.TriggerWorkflowAsync(request.WorkflowId, inputs);
        return outputs.ToDictionary(output => output.Key, output => JsonSerializer.SerializeToElement(output.Value, JsonSerializerOptions.Web));
    }

    private static Task<string> NotifyAsync(IScriptHostServices script, NotificationRequest request) =>
        DoneAsync(script.SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId));

    private static async Task<string> FetchAsync(IScriptHostServices script, Uri url)
    {
        using var response = await script.CreateHttpClient().GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        return Written(new HttpCheckResponse(true));
    }

    private static async Task<string> DoneAsync(Task work)
    {
        await work;
        return "{}";
    }

    private static JsonNode? DetailsOf(Exception exception) =>
        exception switch
        {
            WorkflowVersionRefusedException refused => Details(new WorkflowRefusedDetails(
                refused.WorkflowId, refused.Reason, new WorkflowRefusedVersion(refused.RefusedWorkflowId, refused.RefusedVersionId, refused.Problems))),
            WorkflowStartRefusedException refused => Details(new WorkflowRefusedDetails(refused.WorkflowId, refused.Reason)),
            WorkflowParkedException parked => Details(new WorkflowParkedDetails(parked.WorkflowId, parked.ExecutionId)),
            PluginPermissionDeniedException denied => Details(new PermissionDeniedDetails(denied.Code, denied.Detail)),
            _ => null,
        };

    private static JsonNode? Details<T>(T details) => JsonNode.Parse(NativeJson.Write(details));

    private static string Written<T>(T answer) => NativeJson.Write(answer);

    private static T Read<T>(string request)
        where T : class => NativeJson.Read<T>(request);
}
