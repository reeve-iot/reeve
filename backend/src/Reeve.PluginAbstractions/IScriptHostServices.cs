using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginAbstractions;

/// <summary>The whole surface a script may touch: it REPLACES the raw <see cref="IServiceProvider"/>, so
/// nothing here reaches the DI container. Every operation authorizes as the workflow owner.</summary>
public interface IScriptHostServices
{
    /// <summary>The user every facade operation authorizes as; the script never supplies a user id.</summary>
    [ScriptApiDoc("The id of the user that owns the running workflow. Every facade operation authorizes as this user; the script never supplies a user id.")]
    Guid OwnerUserId { get; }

    /// <summary>The id of the current workflow execution (for correlation/logging).</summary>
    [ScriptApiDoc("The id of the current workflow execution, for correlation and logging.")]
    Guid ExecutionId { get; }

    /// <summary>The logger for the running script. Messages are attributed to the workflow execution.</summary>
    [ScriptApiDoc("The logger for the running script. Messages are attributed to the workflow execution.")]
    ILogger Logger { get; }

    /// <summary>The execution's cancellation token. Facade calls that omit their own token fall back to this one.</summary>
    [ScriptApiDoc("The execution's cancellation token. Facade calls that omit their own token fall back to this one.")]
    CancellationToken CancellationToken { get; }

    /// <summary>Use this rather than <c>DateTime.UtcNow</c> so the script reads the same clock as the rest
    /// of the system, including the test clock.</summary>
    [ScriptApiDoc("The framework time source (System.TimeProvider) backed by the host clock — use Host.Time.GetUtcNow() for time-based logic so the script reads the same clock as the rest of the system (including the test clock).")]
    TimeProvider Time { get; }

    /// <summary>The SSRF egress guard is ON by default and the returned client is pooled — do NOT dispose it.</summary>
    [ScriptApiDoc("Creates a framework-pooled HttpClient for outbound HTTP from the script. The SSRF egress guard is on by default; the returned client is pooled — do not dispose it.")]
    HttpClient CreateHttpClient(ScriptHttpClientOptions? options = null);

    /// <summary>Validated against the device's capability descriptor and the catalog.</summary>
    [ScriptApiDoc("Sends a canonical command to a device (e.g. set light.isOn = true), validated against the device's capability descriptor and the catalog.")]
    Task<DeviceCommandResponse> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command, CancellationToken cancellationToken = default);

    /// <summary>The escape hatch for unmapped vendor properties: written straight to the plugin with no
    /// canonical translation or validation.</summary>
    [ScriptApiDoc("Writes raw vendor property keys/values straight to the device's plugin with no canonical translation — the escape hatch for unmapped vendor properties.")]
    Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Gets the typed detail (capabilities + canonical state) of a single device.")]
    Task<TypedDeviceDetailResponse> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Lists the typed summaries of all devices visible to the workflow owner.")]
    Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> ListDevicesAsync(CancellationToken cancellationToken = default);

    [ScriptApiDoc("Gets the typed detail of several devices in one call.")]
    Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetDevicesAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Gets a device's recent telemetry and state-change history for the given query window.")]
    Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid deviceId, DeviceHistoryQuery query, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Activates a scene by id, applying its device actions.")]
    Task<SceneActivationResult> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Lists the summaries of all scenes visible to the workflow owner.")]
    Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default);

    [ScriptApiDoc("Gets the full detail of a single scene by id.")]
    Task<SceneResponse> GetSceneAsync(Guid sceneId, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Lists the summaries of all workflows owned by the workflow owner.")]
    Task<IReadOnlyCollection<WorkflowSummaryResponse>> ListWorkflowsAsync(CancellationToken cancellationToken = default);

    [ScriptApiDoc("Gets the full detail of a single workflow by id.")]
    Task<WorkflowResponse> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>Triggering another user's workflow throws, as does re-entering one already on this call
    /// chain or nesting beyond a sane depth. Always runs with debug mode OFF.</summary>
    [ScriptApiDoc("Triggers another owner-owned workflow by id and returns its output values. Guards against cycles and unbounded nesting. A start refused before it ran throws WorkflowStartRefusedException (Reason); one refused over a version's compilation is a WorkflowVersionRefusedException (RefusedWorkflowId, RefusedVersionId, Problems with canvas path and port). A workflow that parks on a wait (WaitForTrigger, WaitForProperty, WaitTemplate, or a SubWorkflow whose child parks) before it ends throws WorkflowParkedException (WorkflowId, ExecutionId of the run, which resumes on its own); it returns no outputs. A WaitForDuration does not park it: the script waits for it.")]
    Task<IReadOnlyDictionary<string, object?>> TriggerWorkflowAsync(Guid workflowId, IReadOnlyDictionary<string, object?>? inputs = null, CancellationToken cancellationToken = default);

    /// <summary>Helpers are household-scoped, not per-user; admin-only fields are not exposed.</summary>
    [ScriptApiDoc("Gets a helper's slim value view by id, or null when no such helper exists. Helpers are household-scoped.")]
    Task<ScriptHelperValue?> GetHelperValueAsync(Guid helperId, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Lists the slim value views of all helpers, optionally filtered to those attached to a given logical device.")]
    Task<IReadOnlyList<ScriptHelperValue>> ListHelpersAsync(Guid? attachedToLogicalDeviceId = null, CancellationToken cancellationToken = default);

    /// <summary>A <c>Counter</c> wants <see cref="IncrementHelperAsync"/> for atomic deltas, and an
    /// <c>ExpressionDerived</c> value set here is overwritten by its next evaluation.</summary>
    [ScriptApiDoc("Sets a helper's value to the given JSON. Counter helpers should use IncrementHelperAsync for atomic deltas.")]
    Task SetHelperValueAsync(Guid helperId, string valueJson, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Atomically increments a Counter helper by a delta (which may be negative).")]
    Task IncrementHelperAsync(Guid helperId, long delta, CancellationToken cancellationToken = default);

    /// <summary>Defaults to the workflow owner; pass a user id to notify a different household member.</summary>
    [ScriptApiDoc("Sends a notification. Defaults to the workflow owner when no user id is supplied; pass a user id to notify a different household member.")]
    Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default);

    [ScriptApiDoc("Lists the rooms visible to the workflow owner.")]
    Task<IReadOnlyCollection<RoomResponse>> ListRoomsAsync(CancellationToken cancellationToken = default);

    [ScriptApiDoc("Gets the home/household info (location, settings, etc.) for the workflow owner.")]
    Task<HomeResponse> GetHomeInfoAsync(CancellationToken cancellationToken = default);
}
