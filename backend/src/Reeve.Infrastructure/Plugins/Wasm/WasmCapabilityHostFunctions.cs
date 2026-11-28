using System.Text;
using System.Text.Json;
using Extism.Sdk;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal sealed class WasmCapabilityHostFunctions : IDisposable
{
    private readonly IPluginHostServices _host;
    private readonly ILogger _logger;
    private readonly Guid _instanceId;
    private readonly IKnownSecretRegistry _knownSecrets;
    private readonly TimeSpan _hostCallDeadline;
    private readonly WasmBaselineImportBudget _budget;
    private readonly TimeProvider _time;
    private readonly HashSet<string> _raisedIssueCodes = new(StringComparer.Ordinal);
    private bool _issueCapLogged;

    private readonly MqttBrokerConfig? _mqttBroker;
    private readonly object _mqttGate = new();
    private IMqttConnection? _mqttConn;
    private bool _disposed;

    private static readonly TimeSpan MqttConnectBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MqttConnectPollInterval = TimeSpan.FromMilliseconds(25);
    internal const int MaxDistinctIssueCodes = 64;
    internal static readonly TimeSpan MqttDisconnectBudget = TimeSpan.FromSeconds(5);

    internal const int MaxHttpFetchBodyBytes = 4 * 1024 * 1024;

    public WasmCapabilityHostFunctions(
        IPluginHostServices host,
        ILogger logger,
        IReadOnlyDictionary<string, string>? config,
        Guid instanceId,
        IKnownSecretRegistry knownSecrets,
        TimeSpan? hostCallDeadline = null,
        WasmBaselineImportBudget? baselineBudget = null,
        TimeProvider? timeProvider = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _instanceId = instanceId;
        _knownSecrets = knownSecrets;
        _hostCallDeadline = hostCallDeadline ?? WasmSandboxLimits.Default.CallTimeout;
        _budget = baselineBudget ?? WasmBaselineImportBudget.CreateDefault();
        _time = timeProvider ?? TimeProvider.System;
        _mqttBroker = MqttBrokerConfig.TryParse(config);
    }

    private IReadOnlyDictionary<string, Func<string, string>> CapabilityHandlers() =>
        new Dictionary<string, Func<string, string>>(StringComparer.Ordinal)
        {
            ["secret_protect"] = HandleSecretProtect,
            ["secret_unprotect"] = HandleSecretUnprotect,
            ["audit_write"] = HandleAuditWrite,
            ["issue_raise"] = HandleIssueRaise,
            ["issue_clear"] = HandleIssueClear,
            ["http_fetch"] = HandleHttpFetch,
            ["devices_list"] = HandleDevicesList,
            ["devices_get"] = HandleDevicesGet,
            ["devices_control"] = HandleDevicesControl,
            ["plugins_get_peers"] = HandlePluginsGetPeers,
            ["plugins_invoke"] = HandlePluginsInvoke,
            ["users_push_list"] = HandleUsersPushList,
            ["users_push_delete"] = HandleUsersPushDelete,
            ["scenes_list"] = HandleScenesList,
            ["scenes_activate"] = HandleScenesActivate,
            ["settings_get"] = HandleSettingsGet,
            ["settings_set"] = HandleSettingsSet,
            ["storage_get"] = HandleStorageGet,
            ["storage_put"] = HandleStoragePut,
            ["storage_delete"] = HandleStorageDelete,
            ["storage_exists"] = HandleStorageExists,
            ["cache_get"] = HandleCacheGet,
            ["cache_set"] = HandleCacheSet,
            ["cache_remove"] = HandleCacheRemove,
            ["cache_get_delete"] = HandleCacheGetDelete,
            ["mqtt_publish"] = HandleMqttPublish,
            ["oauth_client_get_token"] = HandleOAuthClientGetToken,
            ["device_meta_get"] = HandleDeviceMetaGet,
            ["device_meta_set"] = HandleDeviceMetaSet,
            ["device_meta_delete"] = HandleDeviceMetaDelete,
            ["device_emit_discovered"] = HandleDeviceEmitDiscovered,
            ["device_emit_state"] = HandleDeviceEmitState,
            ["device_emit_availability"] = HandleDeviceEmitAvailability,
            ["device_emit_removed"] = HandleDeviceEmitRemoved,
        };

    public HostFunction[] Build()
    {
        var functions = new List<HostFunction>
        {
            HostFunction.FromMethod("log", null!, (CurrentPlugin plugin, long level, long msgPtr) =>
                Log(new CurrentPluginMemory(plugin), level, msgPtr)),
        };

        foreach (var (name, handler) in CapabilityHandlers())
        {
            functions.Add(Cap(name, handler));
        }

        return functions.ToArray();
    }

    internal string InvokeCapability(string name, string requestJson)
    {
        if (!CapabilityHandlers().TryGetValue(name, out var handler))
        {
            return WasmAbi.Err(WasmAbi.ErrorNotSupported, message: $"unknown capability '{name}'.");
        }

        return Guard(name, requestJson, handler);
    }

    private HostFunction Cap(string name, Func<string, string> handler) =>
        HostFunction.FromMethod(name, null!, (CurrentPlugin plugin, long reqPtr) =>
            Dispatch(new CurrentPluginMemory(plugin), name, reqPtr, handler));

    internal long Dispatch(IGuestMemory memory, string name, long reqPtr, Func<string, string> handler)
    {
        try
        {
            string request;
            try
            {
                request = memory.ReadString(reqPtr);
            }
            catch (Exception ex)
            {
                return WriteReply(memory, name, WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: $"unreadable request: {ex.Message}"));
            }

            return WriteReply(memory, name, Guard(name, request, handler));
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogWarning(ex, "WASM capability '{Capability}' failed outside its handler; the guest gets no reply.", name));
            return 0;
        }
    }

    private static readonly string ReplyDidNotFit =
        WasmAbi.Err(WasmAbi.ErrorHostError, message: "the reply did not fit in the plugin's memory.");

    internal long WriteReply(IGuestMemory memory, string name, string envelope)
    {
        var offset = TryWrite(memory, envelope);
        if (offset != 0)
        {
            return offset;
        }

        TryLog(() => _logger.LogWarning("WASM capability '{Capability}' could not write its reply into guest memory.", name));
        return TryWrite(memory, ReplyDidNotFit);
    }

    private static long TryWrite(IGuestMemory memory, string envelope)
    {
        var bytes = Encoding.UTF8.GetBytes(envelope);
        var offset = memory.AllocateBlock(bytes.Length);
        if (offset == 0 || memory.BlockLength(offset) < bytes.Length)
        {
            return 0;
        }

        memory.WriteBytes(offset, bytes);
        return offset;
    }

    internal void Log(IGuestMemory memory, long level, long msgPtr)
    {
        var mapped = MapLevel(level);
        if (!_logger.IsEnabled(mapped) || !Admit(_budget.Log, "log"))
        {
            return;
        }

        string message;
        try
        {
            message = memory.ReadString(msgPtr);
        }
        catch (Exception)
        {
            message = "<unreadable>";
        }

        TryLog(() => _logger.Log(mapped, "{WasmPluginMessage}", message));
    }

    private bool Admit(WasmImportWindow window, string import)
    {
        var verdict = window.Take();
        if (verdict == WasmBudgetVerdict.FirstDropInWindow)
        {
            TryLog(() => _logger.LogWarning(
                "WASM plugin instance {InstanceId} exceeded its '{Import}' budget of {Limit} calls per {Window}; further calls are dropped until the window ends.",
                _instanceId, import, window.Limit, window.Length));
        }

        return verdict == WasmBudgetVerdict.Allowed;
    }

    private static string RateLimited(string import) =>
        WasmAbi.Err(WasmAbi.ErrorHostError, code: "rate_limited", message: $"too many '{import}' calls; this one was dropped.");

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
        }
    }

    private string Guard(string name, string request, Func<string, string> handler)
    {
        try
        {
            return handler(request);
        }
        catch (PluginPermissionDeniedException ex)
        {
            return WasmAbi.Denied(ex.Code);
        }
        catch (WasmHostCallEndedException ex)
        {
            TryLog(() => _logger.LogWarning(ex, "WASM capability '{Capability}' was abandoned before its host work finished.", name));
            return WasmAbi.Err(
                WasmAbi.ErrorHostError,
                message: ex.GuestCallEnded
                    ? "the plugin call ended before the host call finished; its outcome is unknown."
                    : $"the host call did not finish within {(long)_hostCallDeadline.TotalMilliseconds} ms; its outcome is unknown.");
        }
        catch (WasmMarshalException ex)
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: ex.Message);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: ex.Message);
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogWarning(ex, "WASM capability '{Capability}' failed.", name));
            return WasmAbi.Err(WasmAbi.ErrorHostError, message: ex.Message);
        }
    }

    private string HandleSecretProtect(string req)
    {
        var r = WasmAbi.ReadRequest<SecretProtectRequest>(req);
        var protectedBytes = _host.DataProtector.Protect(Convert.FromBase64String(r.DataB64 ?? string.Empty));
        return WasmAbi.Ok(new SecretProtectedResult(Convert.ToBase64String(protectedBytes)));
    }

    private string HandleSecretUnprotect(string req)
    {
        var r = WasmAbi.ReadRequest<SecretProtectedResult>(req);
        var plain = _host.DataProtector.Unprotect(Convert.FromBase64String(r.ProtectedB64 ?? string.Empty));
        _knownSecrets.Register(Convert.ToBase64String(plain));
        try
        {
            _knownSecrets.Register(new UTF8Encoding(false, true).GetString(plain));
        }
        catch (DecoderFallbackException)
        {
        }
        return WasmAbi.Ok(new SecretProtectRequest(Convert.ToBase64String(plain)));
    }

    private string HandleAuditWrite(string req)
    {
        if (!Admit(_budget.AuditWrite, "audit_write"))
        {
            return RateLimited("audit_write");
        }

        var r = WasmAbi.ReadRequest<AuditWriteRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Action) || string.IsNullOrWhiteSpace(r.EntityType))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "action and entityType are required.");
        }

        Guid? entityId = Guid.TryParse(r.EntityId, out var id) ? id : null;
        Run(ct => _host.AuditSink.WriteAsync(
            r.Action, r.EntityType, entityId, actorUserId: null, metadata: r.Metadata, ct));
        return WasmAbi.Ok();
    }

    private string HandleIssueRaise(string req)
    {
        if (!Admit(_budget.IssueRaise, "issue_raise"))
        {
            return RateLimited("issue_raise");
        }

        var r = WasmAbi.ReadRequest<IssueRaiseRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Code) || string.IsNullOrWhiteSpace(r.Message))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "code and message are required.");
        }

        if (!Enum.TryParse<Reeve.PluginAbstractions.Repairs.IssueSeverity>(r.Severity, ignoreCase: true, out var severity))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: $"unknown severity '{r.Severity}'.");
        }

        if (!TryRememberIssueCode(r.Code))
        {
            LogIssueCapOnce();
            return RateLimited("issue_raise");
        }

        Run(ct => _host.IssueRegistry.RaiseIssueAsync(
            r.Code, severity, r.Message, r.FixHint, r.RepairFlowId, ToMetadata(r.Metadata), ct));
        return WasmAbi.Ok();
    }

    private bool TryRememberIssueCode(string code)
    {
        lock (_raisedIssueCodes)
        {
            return _raisedIssueCodes.Contains(code.Trim())
                || (_raisedIssueCodes.Count < MaxDistinctIssueCodes && _raisedIssueCodes.Add(code.Trim()));
        }
    }

    private void LogIssueCapOnce()
    {
        lock (_raisedIssueCodes)
        {
            if (_issueCapLogged) return;
            _issueCapLogged = true;
        }

        TryLog(() => _logger.LogWarning(
            "WASM plugin instance {InstanceId} raised more than {Limit} distinct issue codes; raises of further codes are dropped.",
            _instanceId, MaxDistinctIssueCodes));
    }

    private string HandleIssueClear(string req)
    {
        if (!Admit(_budget.IssueClear, "issue_clear"))
        {
            return RateLimited("issue_clear");
        }

        var r = WasmAbi.ReadRequest<IssueClearRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Code))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "code is required.");
        }

        Run(ct => _host.IssueRegistry.ClearIssueAsync(r.Code, ct));
        return WasmAbi.Ok();
    }

    private string HandleHttpFetch(string req)
    {
        var egress = _host.TryGet<IHttpEgress>();
        if (egress is null)
        {
            return WasmAbi.Denied(PluginPermissions.HttpOutbound);
        }

        var r = WasmAbi.ReadRequest<HttpFetchRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Url) || string.IsNullOrWhiteSpace(r.Method))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "method and url are required.");
        }

        var timeout = r.TimeoutMs is int ms and > 0 && TimeSpan.FromMilliseconds(ms) < _hostCallDeadline
            ? TimeSpan.FromMilliseconds(ms)
            : _hostCallDeadline;
        using var client = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = timeout });

        using var request = new HttpRequestMessage(new System.Net.Http.HttpMethod(r.Method), r.Url);
        if (!string.IsNullOrEmpty(r.BodyB64))
        {
            request.Content = new ByteArrayContent(Convert.FromBase64String(r.BodyB64));
        }

        if (r.Headers is not null)
        {
            foreach (var (name, value) in r.Headers)
            {
                if (!request.Headers.TryAddWithoutValidation(name, value))
                {
                    request.Content?.Headers.TryAddWithoutValidation(name, value);
                }
            }
        }

        using var deadline = WasmAbi.HostCallDeadline(timeout);
        try
        {
            using var response = WasmAbi.RunSync(
                ct => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), deadline.Token);

            var hasBody = request.Method != System.Net.Http.HttpMethod.Head
                && response.StatusCode is not System.Net.HttpStatusCode.NoContent
                    and not System.Net.HttpStatusCode.NotModified;

            if (hasBody && response.Content.Headers.ContentLength > MaxHttpFetchBodyBytes)
            {
                return BodyTooLarge();
            }

            byte[] bodyBytes = [];
            if (hasBody)
            {
                var read = WasmAbi.RunSync(ct => ReadBoundedAsync(response.Content, MaxHttpFetchBodyBytes, ct), deadline.Token);
                if (read is null)
                {
                    return BodyTooLarge();
                }

                bodyBytes = read;
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in response.Headers)
            {
                headers[h.Key] = string.Join(", ", h.Value);
            }
            foreach (var h in response.Content.Headers)
            {
                headers[h.Key] = string.Join(", ", h.Value);
            }

            return WasmAbi.Ok(new HttpFetchResponse((int)response.StatusCode, headers, Convert.ToBase64String(bodyBytes)));
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested || ex.InnerException is TimeoutException)
        {
            if (WasmAbi.GuestCallEnded)
            {
                throw new WasmHostCallEndedException(guestCallEnded: true, ex);
            }

            return TimedOut(timeout);
        }
    }

    private T Run<T>(Func<CancellationToken, Task<T>> work)
    {
        using var deadline = WasmAbi.HostCallDeadline(_hostCallDeadline);
        try
        {
            return WasmAbi.RunSync(work, deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new WasmHostCallEndedException(WasmAbi.GuestCallEnded, ex);
        }
    }

    private void Run(Func<CancellationToken, Task> work)
    {
        using var deadline = WasmAbi.HostCallDeadline(_hostCallDeadline);
        try
        {
            WasmAbi.RunSync(work, deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new WasmHostCallEndedException(WasmAbi.GuestCallEnded, ex);
        }
    }

    private static string BodyTooLarge() =>
        WasmAbi.Err(WasmAbi.ErrorHostError, message: $"the response body exceeds {MaxHttpFetchBodyBytes} bytes.");

    private static string TimedOut(TimeSpan timeout) =>
        WasmAbi.Err(WasmAbi.ErrorHostError, message: $"the request timed out after {(long)timeout.TotalMilliseconds} ms; its outcome is unknown.");

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private string HandleDevicesList(string _)
    {
        var read = _host.TryGet<IDeviceReadAccess>();
        if (read is null)
        {
            return WasmAbi.Denied(PluginPermissions.DevicesRead);
        }

        var devices = Run(ct => read.GetVisibleDevicesAsync(ct));
        return WasmAbi.Ok(devices);
    }

    private string HandleDevicesGet(string req)
    {
        var read = _host.TryGet<IDeviceReadAccess>();
        if (read is null)
        {
            return WasmAbi.Denied(PluginPermissions.DevicesRead);
        }

        var r = WasmAbi.ReadRequest<DeviceIdRequest>(req);
        if (!Guid.TryParse(r.DeviceId, out var id))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceId must be a GUID.");
        }

        var device = Run(ct => read.GetDeviceAsync(id, ct));
        return WasmAbi.Ok(device);
    }

    private string HandleDevicesControl(string req)
    {
        var control = _host.TryGet<IDeviceControlAccess>();
        if (control is null)
        {
            return WasmAbi.Denied(PluginPermissions.DevicesControl);
        }

        var r = WasmAbi.ReadRequest<DevicesControlRequest>(req);
        if (!Guid.TryParse(r.DeviceId, out var id))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceId must be a GUID.");
        }

        if (r.Command.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "command is required.");
        }

        var command = r.Command.Deserialize<CanonicalDeviceCommandRequest>(WasmAbi.Json);
        if (command is null)
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "command is required.");
        }

        var result = Run(ct => control.SendCanonicalCommandAsync(id, command, ct));
        return WasmAbi.Ok(result);
    }

    private string HandlePluginsGetPeers(string _)
    {
        var peers = _host.TryGet<IPeerPluginInvoke>();
        if (peers is null)
        {
            return WasmAbi.Denied(PluginPermissions.PluginsInvoke);
        }

        return WasmAbi.Ok(peers.GetPeers());
    }

    private string HandlePluginsInvoke(string req)
    {
        var peers = _host.TryGet<IPeerPluginInvoke>();
        if (peers is null)
        {
            return WasmAbi.Denied(PluginPermissions.PluginsInvoke);
        }

        var r = WasmAbi.ReadRequest<PluginsInvokeRequest>(req);
        if (string.IsNullOrWhiteSpace(r.PluginTypeId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "pluginTypeId is required.");
        }

        Guid? instanceId = null;
        if (!string.IsNullOrWhiteSpace(r.InstanceId))
        {
            if (!Guid.TryParse(r.InstanceId, out var parsed))
            {
                return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "instanceId must be a GUID when supplied.");
            }
            instanceId = parsed;
        }

        try
        {
            var reply = Run(ct =>
                peers.InvokeAsync(r.PluginTypeId!, r.Payload ?? string.Empty, instanceId, ct));
            return WasmAbi.Ok(reply);
        }
        catch (PeerPluginNotAvailableException ex)
        {
            return WasmAbi.Err(WasmAbi.ErrorNotSupported, code: "peer_unavailable", message: ex.Message);
        }
        catch (PeerPluginAmbiguousException ex)
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, code: "peer_ambiguous", message: ex.Message);
        }
        catch (PeerInvokeException ex)
        {
            return WasmAbi.Err(WasmAbi.ErrorHostError, code: "peer_invoke_failed", message: ex.Message);
        }
    }

    private string HandleUsersPushList(string req)
    {
        var push = _host.TryGet<IPushDeviceAccess>();
        if (push is null)
        {
            return WasmAbi.Denied(PluginPermissions.UsersPush);
        }

        var r = WasmAbi.ReadRequest<UserIdRequest>(req);
        if (!Guid.TryParse(r.UserId, out var userId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "userId must be a GUID.");
        }

        var devices = Run(ct => push.GetPushDevicesAsync(userId, ct));
        return WasmAbi.Ok(devices);
    }

    private string HandleUsersPushDelete(string req)
    {
        var push = _host.TryGet<IPushDeviceAccess>();
        if (push is null)
        {
            return WasmAbi.Denied(PluginPermissions.UsersPush);
        }

        var r = WasmAbi.ReadRequest<DeviceIdRequest>(req);
        if (!Guid.TryParse(r.DeviceId, out var deviceId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceId must be a GUID.");
        }

        Run(ct => push.DeletePushDeviceAsync(deviceId, ct));
        return WasmAbi.Ok();
    }

    private string HandleScenesList(string _)
    {
        var scenes = _host.TryGet<ISceneControlAccess>();
        if (scenes is null)
        {
            return WasmAbi.Denied(PluginPermissions.ScenesControl);
        }

        var result = Run(ct =>
            scenes.WithSceneServiceAsync((svc, inner) => svc.GetScenesAsync(inner), ct));
        return WasmAbi.Ok(result);
    }

    private string HandleScenesActivate(string req)
    {
        var scenes = _host.TryGet<ISceneControlAccess>();
        if (scenes is null)
        {
            return WasmAbi.Denied(PluginPermissions.ScenesControl);
        }

        var r = WasmAbi.ReadRequest<SceneIdRequest>(req);
        if (!Guid.TryParse(r.SceneId, out var sceneId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "sceneId must be a GUID.");
        }

        Run(ct =>
            scenes.WithSceneServiceAsync((svc, inner) => svc.ActivateSceneAsync(sceneId, inner), ct));
        return WasmAbi.Ok();
    }

    private string HandleSettingsGet(string req)
    {
        var settings = _host.TryGet<ISettingsStoreAccess>();
        if (settings is null)
        {
            return WasmAbi.Denied(PluginPermissions.Settings);
        }

        var r = WasmAbi.ReadRequest<SettingsGetRequest>(req);
        if (string.IsNullOrWhiteSpace(r.IntegrationKey) || string.IsNullOrWhiteSpace(r.SettingKey))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "integrationKey and settingKey are required.");
        }

        var value = Run(ct => settings.WithSettingsStoreAsync(
            (store, inner) => store.GetValueAsync<string>(r.IntegrationKey!, r.SettingKey!, inner), ct));
        return WasmAbi.Ok(new SettingsValueResponse(value));
    }

    private string HandleSettingsSet(string req)
    {
        var settings = _host.TryGet<ISettingsStoreAccess>();
        if (settings is null)
        {
            return WasmAbi.Denied(PluginPermissions.Settings);
        }

        var r = WasmAbi.ReadRequest<SettingsSetRequest>(req);
        if (string.IsNullOrWhiteSpace(r.IntegrationKey) || string.IsNullOrWhiteSpace(r.SettingKey))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "integrationKey and settingKey are required.");
        }

        Run(ct => settings.WithSettingsStoreAsync(
            (store, inner) => store.SaveValueAsync<string?>(r.IntegrationKey!, r.SettingKey!, r.Value, DateTimeOffset.UtcNow, inner),
            ct));
        return WasmAbi.Ok();
    }

    private string HandleStorageGet(string req)
    {
        var storage = _host.TryGet<IObjectStorageAccess>();
        if (storage is null)
        {
            return WasmAbi.Denied(PluginPermissions.Storage);
        }

        var r = WasmAbi.ReadRequest<StorageKeyRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        }

        var bytes = Run(ct => storage.Storage.GetBytesAsync(r.Key!, ct));
        return WasmAbi.Ok(new StorageGetResponse(bytes is null ? null : Convert.ToBase64String(bytes)));
    }

    private string HandleStoragePut(string req)
    {
        var storage = _host.TryGet<IObjectStorageAccess>();
        if (storage is null)
        {
            return WasmAbi.Denied(PluginPermissions.Storage);
        }

        var r = WasmAbi.ReadRequest<StoragePutRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        }

        byte[] data;
        try
        {
            data = string.IsNullOrEmpty(r.DataB64) ? Array.Empty<byte>() : Convert.FromBase64String(r.DataB64);
        }
        catch (FormatException)
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "dataB64 must be valid base64.");
        }

        Run(ct => storage.Storage.PutBytesAsync(r.Key!, data, null, ct));
        return WasmAbi.Ok();
    }

    private string HandleStorageDelete(string req)
    {
        var storage = _host.TryGet<IObjectStorageAccess>();
        if (storage is null)
        {
            return WasmAbi.Denied(PluginPermissions.Storage);
        }

        var r = WasmAbi.ReadRequest<StorageKeyRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        }

        var deleted = Run(ct => storage.Storage.DeleteAsync(r.Key!, ct));
        return WasmAbi.Ok(new StorageBoolResponse(deleted));
    }

    private string HandleStorageExists(string req)
    {
        var storage = _host.TryGet<IObjectStorageAccess>();
        if (storage is null)
        {
            return WasmAbi.Denied(PluginPermissions.Storage);
        }

        var r = WasmAbi.ReadRequest<StorageKeyRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        }

        var exists = Run(ct => storage.Storage.ExistsAsync(r.Key!, ct));
        return WasmAbi.Ok(new StorageBoolResponse(exists));
    }

    private string HandleCacheGet(string req)
    {
        var cache = _host.TryGet<IPluginDistributedCache>();
        if (cache is null) return WasmAbi.Denied(PluginPermissions.Cache);
        var r = WasmAbi.ReadRequest<CacheKeyRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key)) return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        var value = Run(ct => cache.GetAsync(r.Key!, ct));
        return WasmAbi.Ok(new CacheValueResponse(value));
    }

    private string HandleCacheSet(string req)
    {
        var cache = _host.TryGet<IPluginDistributedCache>();
        if (cache is null) return WasmAbi.Denied(PluginPermissions.Cache);
        var r = WasmAbi.ReadRequest<CacheSetRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key)) return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        var ttl = r.TtlSeconds is { } s and > 0
            ? TimeSpan.FromSeconds((double)Math.Min(s, (ulong)PluginDistributedCache.MaxTtl.TotalSeconds))
            : (TimeSpan?)null;
        Run(ct => cache.SetAsync(r.Key!, r.Value ?? string.Empty, ttl, ct));
        return WasmAbi.Ok(new CacheBoolResponse(true));
    }

    private string HandleCacheRemove(string req)
    {
        var cache = _host.TryGet<IPluginDistributedCache>();
        if (cache is null) return WasmAbi.Denied(PluginPermissions.Cache);
        var r = WasmAbi.ReadRequest<CacheKeyRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key)) return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        Run(ct => cache.RemoveAsync(r.Key!, ct));
        return WasmAbi.Ok(new CacheBoolResponse(true));
    }

    private string HandleCacheGetDelete(string req)
    {
        var cache = _host.TryGet<IPluginDistributedCache>();
        if (cache is null) return WasmAbi.Denied(PluginPermissions.Cache);
        var r = WasmAbi.ReadRequest<CacheKeyRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Key)) return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "key is required.");
        var value = Run(ct => cache.GetDeleteAsync(r.Key!, ct));
        return WasmAbi.Ok(new CacheValueResponse(value));
    }

    private string HandleMqttPublish(string req)
    {
        var openMqtt = WasmMqttSessions.Granted(_host, _instanceId.ToString("N"));
        if (openMqtt is null) return WasmAbi.Denied(PluginPermissions.MqttOutbound);
        if (_mqttBroker is null) return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "no MQTT broker configured for this instance.");
        var r = WasmAbi.ReadRequest<MqttPublishRequest>(req);
        if (string.IsNullOrWhiteSpace(r.Topic)) return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "topic is required.");
        var qos = (MqttReliability)Math.Clamp(r.Qos ?? 0, 0, 2);
        var conn = EnsureMqtt(openMqtt);
        Run(ct => conn.PublishAsync(
            new MqttOutboundMessage(r.Topic!, r.Payload ?? string.Empty, qos, r.Retain ?? false),
            ct));
        return WasmAbi.Ok(new CacheBoolResponse(true));
    }

    private IMqttConnection EnsureMqtt(Func<MqttConnectionOptions, IMqttConnection> openMqtt)
    {
        lock (_mqttGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mqttConn is not null) return _mqttConn;
            var b = _mqttBroker!;
            var opts = new MqttConnectionOptions(
                Role: $"wasm-{_instanceId:N}",
                UseTls: b.UseTls,
                Host: b.Host,
                Port: b.Port,
                Username: b.Username,
                Password: b.Password);
            _mqttConn = openMqtt(opts);
            var conn = _mqttConn;
            Run(async ct =>
            {
                await conn.ConnectAsync(ct).ConfigureAwait(false);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(MqttConnectBudget);
                while (!conn.IsConnected)
                {
                    try
                    {
                        await Task.Delay(MqttConnectPollInterval, cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            });
            return _mqttConn;
        }
    }

    private string HandleOAuthClientGetToken(string req)
    {
        var oauth = _host.TryGet<IOAuthClientTokenAccess>();
        if (oauth is null)
        {
            return WasmAbi.Denied(PluginPermissions.OAuthClient);
        }

        var r = WasmAbi.ReadRequest<OAuthClientGetTokenRequest>(req);
        if (!Guid.TryParse(r.PluginInstanceId, out var instanceId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "pluginInstanceId must be a GUID.");
        }

        var tokens = Run(ct => oauth.GetAsync(instanceId, ct));
        return WasmAbi.Ok(tokens);
    }

    private string HandleDeviceMetaGet(string req)
    {
        var read = _host.TryGet<IDeviceReadAccess>();
        if (read is null)
        {
            return WasmAbi.Denied(PluginPermissions.DevicesRead);
        }

        var r = WasmAbi.ReadRequest<DeviceIdRequest>(req);
        if (!Guid.TryParse(r.DeviceId, out var id))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceId must be a GUID.");
        }

        var doc = Run(ct => read.DeviceMetadata.GetAsync(id, ct));
        try
        {
            JsonElement? meta = doc is null ? null : doc.RootElement.Clone();
            return WasmAbi.Ok(new DeviceMetaResponse(meta));
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private string HandleDeviceMetaSet(string req)
    {
        var read = _host.TryGet<IDeviceReadAccess>();
        if (read is null)
        {
            return WasmAbi.Denied(PluginPermissions.DevicesRead);
        }

        var r = WasmAbi.ReadRequest<DeviceMetaSetRequest>(req);
        if (!Guid.TryParse(r.DeviceId, out var id))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceId must be a GUID.");
        }

        var metadata = r.Metadata;
        Run(async ct =>
        {
            using var metaDoc = metadata.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? null
                : JsonDocument.Parse(metadata.GetRawText());
            await read.DeviceMetadata.SetAsync(id, metaDoc, ct).ConfigureAwait(false);
        });
        return WasmAbi.Ok();
    }

    private string HandleDeviceMetaDelete(string req)
    {
        var read = _host.TryGet<IDeviceReadAccess>();
        if (read is null)
        {
            return WasmAbi.Denied(PluginPermissions.DevicesRead);
        }

        var r = WasmAbi.ReadRequest<DeviceIdRequest>(req);
        if (!Guid.TryParse(r.DeviceId, out var id))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceId must be a GUID.");
        }

        Run(ct => read.DeviceMetadata.DeleteAsync(id, ct));
        return WasmAbi.Ok();
    }

    private string HandleDeviceEmitDiscovered(string req)
    {
        var device = WasmAbi.ReadRequest<TypedDiscoveredDevice>(req);
        if (string.IsNullOrWhiteSpace(device.SourceId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "sourceId is required.");
        }

        if (string.IsNullOrWhiteSpace(device.FriendlyName))
        {
            device = device with { FriendlyName = device.SourceId };
        }

        Run(ct => _host.DeviceEvents.DeviceDiscoveredAsync(device, ct));
        return WasmAbi.Ok();
    }

    private string HandleDeviceEmitState(string req)
    {
        var r = WasmAbi.ReadRequest<DeviceEmitStateRequest>(req);
        if (string.IsNullOrWhiteSpace(r.DeviceSourceId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceSourceId is required.");
        }

        var stateJson = r.StateJson ?? "{}";
        if (!WasmCanonicalState.TryRead(r.DeviceSourceId!, stateJson, out var canonical, out var refusal))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: refusal);
        }

        Run(ct => canonical is null
            ? _host.DeviceEvents.DeviceStateChangedAsync(r.DeviceSourceId!, stateJson, ct)
            : _host.DeviceEvents.DeviceStateChangedAsync(r.DeviceSourceId!, canonical, rawVendorPayload: null, ct));
        return WasmAbi.Ok();
    }

    private string HandleDeviceEmitAvailability(string req)
    {
        var r = WasmAbi.ReadRequest<DeviceEmitAvailabilityRequest>(req);
        if (string.IsNullOrWhiteSpace(r.DeviceSourceId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceSourceId is required.");
        }

        Run(ct =>
            _host.DeviceEvents.DeviceAvailabilityChangedAsync(r.DeviceSourceId!, r.Online, ct));
        return WasmAbi.Ok();
    }

    private string HandleDeviceEmitRemoved(string req)
    {
        var r = WasmAbi.ReadRequest<DeviceSourceIdRequest>(req);
        if (string.IsNullOrWhiteSpace(r.DeviceSourceId))
        {
            return WasmAbi.Err(WasmAbi.ErrorInvalidRequest, message: "deviceSourceId is required.");
        }

        Run(ct =>
            _host.DeviceEvents.DeviceRemovedAsync(r.DeviceSourceId!, ct));
        return WasmAbi.Ok();
    }

    private static IReadOnlyDictionary<string, object?>? ToMetadata(JsonElement? metadata)
    {
        if (metadata is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            dict[property.Name] = property.Value.Clone();
        }
        return dict;
    }

    private static Microsoft.Extensions.Logging.LogLevel MapLevel(long guestLevel) => guestLevel switch
    {
        <= 0 => Microsoft.Extensions.Logging.LogLevel.Trace,
        1 => Microsoft.Extensions.Logging.LogLevel.Debug,
        2 => Microsoft.Extensions.Logging.LogLevel.Information,
        3 => Microsoft.Extensions.Logging.LogLevel.Warning,
        4 => Microsoft.Extensions.Logging.LogLevel.Error,
        _ => Microsoft.Extensions.Logging.LogLevel.Critical,
    };

    private sealed record SecretProtectRequest(string? DataB64);
    private sealed record SecretProtectedResult(string? ProtectedB64);
    private sealed record AuditWriteRequest(string? Action, string? EntityType, string? EntityId, JsonElement? Metadata);
    private sealed record IssueRaiseRequest(string? Code, string? Severity, string? Message, string? FixHint, string? RepairFlowId, JsonElement? Metadata);
    private sealed record IssueClearRequest(string? Code);
    private sealed record DeviceIdRequest(string? DeviceId);
    private sealed record DevicesControlRequest(string? DeviceId, JsonElement Command);
    private sealed record HttpFetchRequest(string? Method, string? Url, Dictionary<string, string>? Headers, string? BodyB64, int? TimeoutMs);
    private sealed record HttpFetchResponse(int Status, Dictionary<string, string> Headers, string BodyB64);
    private sealed record PluginsInvokeRequest(string? PluginTypeId, string? Payload, string? InstanceId);
    private sealed record UserIdRequest(string? UserId);
    private sealed record SceneIdRequest(string? SceneId);
    private sealed record SettingsGetRequest(string? IntegrationKey, string? SettingKey);
    private sealed record SettingsSetRequest(string? IntegrationKey, string? SettingKey, string? Value);
    private sealed record SettingsValueResponse(string? Value);
    private sealed record StorageKeyRequest(string? Key);
    private sealed record StoragePutRequest(string? Key, string? DataB64);
    private sealed record StorageGetResponse(string? DataB64);
    private sealed record StorageBoolResponse(bool Value);
    private sealed record CacheKeyRequest(string? Key);
    private sealed record CacheSetRequest(string? Key, string? Value, ulong? TtlSeconds);
    private sealed record CacheValueResponse(string? Value);
    private sealed record CacheBoolResponse(bool Value);
    private sealed record MqttPublishRequest(string? Topic, string? Payload, int? Qos, bool? Retain);
    private sealed record OAuthClientGetTokenRequest(string? PluginInstanceId);
    private sealed record DeviceMetaResponse(JsonElement? Metadata);
    private sealed record DeviceMetaSetRequest(string? DeviceId, JsonElement Metadata);
    private sealed record DeviceEmitStateRequest(string? DeviceSourceId, string? StateJson);
    private sealed record DeviceEmitAvailabilityRequest(string? DeviceSourceId, bool Online);
    private sealed record DeviceSourceIdRequest(string? DeviceSourceId);

    internal sealed record MqttBrokerConfig(string Host, int Port, string? Username, string? Password, bool UseTls)
    {
        public static MqttBrokerConfig? TryParse(IReadOnlyDictionary<string, string>? config)
        {
            if (config is null) return null;
            if (!config.TryGetValue("Host", out var host) || string.IsNullOrWhiteSpace(host)) return null;
            var useTls = config.TryGetValue("UseTls", out var tls) && bool.TryParse(tls, out var t) && t;
            var port = config.TryGetValue("Port", out var p) && int.TryParse(p, out var pv) ? pv : MqttTopicHelpers.DefaultBrokerPort(useTls);
            var user = config.TryGetValue("Username", out var u) && !string.IsNullOrWhiteSpace(u) ? u : null;
            var pass = config.TryGetValue("Password", out var pw) && !string.IsNullOrWhiteSpace(pw) ? pw : null;
            return new MqttBrokerConfig(host, port, user, pass, useTls);
        }
    }

    public void Dispose()
    {
        IMqttConnection? conn;
        lock (_mqttGate)
        {
            if (_disposed) return;
            _disposed = true;
            conn = _mqttConn;
            _mqttConn = null;
        }

        Repairs.PluginIssueRegistry.ForgetInstance(_instanceId);
        if (conn is null) return;
        try { WasmAbi.RunSync(() => conn.DisposeAsync().AsTask().WaitAsync(MqttDisconnectBudget, _time)); }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "WASM plugin instance {InstanceId}: the MQTT broker did not answer the disconnect within {Budget}; the connection was abandoned.",
                _instanceId, MqttDisconnectBudget);
        }
        catch (Exception ex) { _logger.LogDebug(ex, "WASM MQTT connection dispose failed (best-effort)."); }
    }
}
