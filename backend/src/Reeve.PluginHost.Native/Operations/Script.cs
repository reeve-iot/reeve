using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Egress;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class ScriptOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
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
        Serve(NativeOperations.ScriptRooms, async (script, _) => new RoomListResponse([.. await script.ListRoomsAsync().ConfigureAwait(false)]));
        Serve(NativeOperations.ScriptHome, (script, _) => script.GetHomeInfoAsync());
        Serve(NativeOperations.ScriptClock, (script, _) => Task.FromResult(new ClockResponse(script.Time.GetUtcNow())));
        operations.Handle(NativeOperations.ScriptHelpersSet, (host, request, _) => Script(host).SetHelperValueAsync(request.HelperId, request.ValueJson));
        operations.Handle(NativeOperations.ScriptHelpersIncrement, (host, request, _) => Script(host).IncrementHelperAsync(request.HelperId, request.Delta));
        operations.Handle(NativeOperations.ScriptNotify, (host, request, _) => Script(host).SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId));
        operations.Handle(NativeOperations.ScriptHttpCheck, CheckAsync);

        void Serve<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, Func<IScriptHostServices, TRequest, Task<TResponse>> serve)
            where TRequest : class
            where TResponse : class =>
            operations.Handle(operation, (host, request, _) => serve(Script(host), request));
    }

    private static IScriptHostServices Script(NativeHost host) => host.Service<IScriptHostServices>(NativeServices.Script);

    private static async Task<WorkflowTriggerResponse> TriggerAsync(IScriptHostServices script, WorkflowTriggerRequest request)
    {
        var inputs = request.Inputs?.ToDictionary(input => input.Key, input => (object?)input.Value);
        var outputs = await script.TriggerWorkflowAsync(request.WorkflowId, inputs, CancellationToken.None).ConfigureAwait(false);
        return new WorkflowTriggerResponse(outputs.ToDictionary(
            output => output.Key,
            output => JsonSerializer.SerializeToElement(output.Value, BlockValueJson.Default.Object)));
    }

    private static async Task<HttpCheckResponse> CheckAsync(NativeHost host, HttpCheckRequest request, CancellationToken cancellationToken)
    {
        var script = Script(host);
        var egress = host.Find<IHttpEgress>() as PoolHttpEgress;
        try
        {
            using var client = script.CreateHttpClient();
            await egress!.AdmitAsync(request.Url, cancellationToken).ConfigureAwait(false);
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
}
