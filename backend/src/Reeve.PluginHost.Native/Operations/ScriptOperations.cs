using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Facade;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Native.Operations;

internal static class ScriptOperations
{
    public static void Register(NativeHostOperations operations)
    {
        Serve(NativeOperations.ScriptDevicesControl, (script, request) => script.ControlDeviceAsync(request.DeviceId, request.Command));
        Serve(NativeOperations.ScriptDevicesRawProperties, (script, request) => script.SetRawPropertiesAsync(request.DeviceId, request.Properties));
        Serve(NativeOperations.ScriptDevicesGet, (script, request) => script.GetDeviceAsync(request.DeviceId));
        Serve(NativeOperations.ScriptDevicesList, async (script, _) => new DeviceListResponse([.. await script.ListDevicesAsync().ConfigureAwait(false)]));
        Serve(NativeOperations.ScriptDevicesMany, async (script, request) => new DeviceDetailsResponse([.. await script.GetDevicesAsync(request.DeviceIds).ConfigureAwait(false)]));
        Serve(NativeOperations.ScriptDevicesHistory, (script, request) => script.GetDeviceHistoryAsync(request.DeviceId, request.Filter ?? new()));
        Serve(NativeOperations.ScriptScenesActivate, (script, request) => script.ActivateSceneAsync(request.SceneId));
        Serve(NativeOperations.ScriptScenesList, async (script, _) => new SceneListResponse([.. await script.GetScenesAsync().ConfigureAwait(false)]));
        Serve(NativeOperations.ScriptScenesGet, (script, request) => script.GetSceneAsync(request.SceneId));
        Serve(NativeOperations.ScriptWorkflowsList, async (script, _) => new WorkflowListResponse([.. await script.ListWorkflowsAsync().ConfigureAwait(false)]));
        Serve(NativeOperations.ScriptWorkflowsGet, (script, request) => script.GetWorkflowAsync(request.WorkflowId));
        Serve(NativeOperations.ScriptWorkflowsTrigger, TriggerAsync);
        Serve(NativeOperations.ScriptHelpersGet, async (script, request) => new HelperGetResponse(await script.GetHelperValueAsync(request.HelperId).ConfigureAwait(false)));
        Serve(NativeOperations.ScriptHelpersList, async (script, request) => new HelperListResponse(await script.ListHelpersAsync(request.AttachedToLogicalDeviceId).ConfigureAwait(false)));
        Serve(NativeOperations.ScriptHelpersSet, (script, request) => EmptyAfterAsync(script.SetHelperValueAsync(request.HelperId, request.ValueJson)));
        Serve(NativeOperations.ScriptHelpersIncrement, (script, request) => EmptyAfterAsync(script.IncrementHelperAsync(request.HelperId, request.Delta)));
        Serve(NativeOperations.ScriptRooms, async (script, _) => new RoomListResponse([.. await script.ListRoomsAsync().ConfigureAwait(false)]));
        Serve(NativeOperations.ScriptHome, (script, _) => script.GetHomeInfoAsync());
        Serve(NativeOperations.ScriptNotify, (script, request) => EmptyAfterAsync(script.SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId)));
        Serve(NativeOperations.ScriptClock, (script, _) => Task.FromResult(new ClockResponse(script.Time.GetUtcNow())));
        operations.Handle(NativeOperations.ScriptHttpCheck, (host, request) => CheckAsync(ServicesOf(host), request.Url), ScriptFailures.ErrorOf);

        void Serve<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, Func<IScriptHostServices, TRequest, Task<TResponse>> serve)
            where TRequest : class
            where TResponse : class =>
            operations.Handle(operation, (host, request) => serve(ScriptOf(ServicesOf(host)), request), ScriptFailures.ErrorOf);
    }

    private static IWorkflowHostServices? ServicesOf(NativeHost host) => ((NativeBlockRun)host).Context.HostServices;

    private static IScriptHostServices ScriptOf(IWorkflowHostServices? services) =>
        services?.TryGet<IScriptHostServices>()
        ?? throw new NativeFailureException(new NativeError(
            NativeErrorCodes.ServiceUnavailable, $"The plugin type is not granted the script host ({PluginPermissions.WorkflowsScriptHost})."));

    private static async Task<WorkflowTriggerResponse> TriggerAsync(IScriptHostServices script, WorkflowTriggerRequest request)
    {
        var inputs = request.Inputs?.ToDictionary(input => input.Key, input => (object?)input.Value);
        var outputs = await script.TriggerWorkflowAsync(request.WorkflowId, inputs).ConfigureAwait(false);
        return new WorkflowTriggerResponse(outputs.ToDictionary(output => output.Key, output => ElementOf(output.Value)));
    }

    private static JsonElement ElementOf(object? value) =>
        value is null
            ? JsonElement.Parse("null")
            : JsonSerializer.SerializeToElement(value, NativeJson.Options.GetTypeInfo(value.GetType()));

    private static async Task<HttpCheckResponse> CheckAsync(IWorkflowHostServices? services, Uri url)
    {
        var script = ScriptOf(services);
        var egress = services?.TryGet<IHttpEgress>() as PoolHttpEgress;
        try
        {
            using var client = script.CreateHttpClient();
            await egress!.AdmitAsync(url, script.CancellationToken).ConfigureAwait(false);
            return new HttpCheckResponse(true);
        }
        catch (PluginEgressNotAllowedException refused)
        {
            return new HttpCheckResponse(false, refused.Message);
        }
        catch (InvalidOperationException ungranted) when (egress is null)
        {
            return new HttpCheckResponse(false, ungranted.Message);
        }
    }

    private static async Task<Empty> EmptyAfterAsync(Task work)
    {
        await work.ConfigureAwait(false);
        return Empty.Value;
    }
}

internal static class ScriptFailures
{
    public static NativeError ErrorOf(Exception exception)
    {
        return exception switch
        {
            WorkflowVersionRefusedException refused => With(
                NativeErrorCodes.WorkflowRefused,
                new WorkflowRefusedDetails(refused.WorkflowId, refused.Reason, new WorkflowRefusedVersion(refused.RefusedWorkflowId, refused.RefusedVersionId, refused.Problems))),
            WorkflowStartRefusedException refused => With(NativeErrorCodes.WorkflowRefused, new WorkflowRefusedDetails(refused.WorkflowId, refused.Reason)),
            WorkflowParkedException parked => With(NativeErrorCodes.WorkflowParked, new WorkflowParkedDetails(parked.WorkflowId, parked.ExecutionId)),
            PluginPermissionDeniedException denied => With(NativeErrorCodes.PermissionDenied, new PermissionDeniedDetails(denied.Code, denied.Detail)),
            HostLimitReachedException => Of(NativeErrorCodes.LimitReached),
            OperationCanceledException => Of(NativeErrorCodes.Cancelled),
            TimeoutException => Of(NativeErrorCodes.Timeout),
            ArgumentException => Of(NativeErrorCodes.InvalidArgument),
            NotSupportedException => Of(NativeErrorCodes.NotSupported),
            ObjectDisposedException => Of(NativeErrorCodes.InvalidState),
            InvalidOperationException => Of(NativeErrorCodes.InvalidOperation),
            _ => Of(NativeErrorCodes.Failed),
        };

        NativeError Of(string code) => new(code, exception.Message);

        NativeError With<TDetails>(string code, TDetails details) =>
            Of(code) with { Details = JsonSerializer.SerializeToElement(details, NativeJson.Info<TDetails>()) };
    }
}
