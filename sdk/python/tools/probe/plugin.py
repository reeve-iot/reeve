"""Reeve notification-sink plugin (reeve:plugin@1.0.0) — the e2e CACHE PROBE.

This is the SDK-based incarnation of the Phase-0 feasibility probe: instead of an
inline, hand-rolled host stub, it is the scaffolder's ``notification-sink`` output
(the block marked GENERATED, verbatim from ``reeve-plugin scaffold
notification-sink``) with the callback skeletons filled in with the cache-probe
logic.  This validates the WHOLE stack — the ``reeve_plugin`` library + the
scaffolder + the extism-py freeze (wizer + PYTHONPATH) + the real libextism host
(WasmPythonCapabilityEndToEndTests).

The GENERATED block wires the host imports + ``@plugin_fn`` exports that
extism-py's single-file decorator scan must see in THIS file; the logic lives in
the ``reeve_plugin`` library reached through the ``_callbacks`` below.
"""
import extism
import reeve_plugin as reeve

@extism.import_fn("extism:host/user", "log")
def __host_log(level: int, message: str): ...

@extism.import_fn("extism:host/user", "secret_protect")
def __host_secret_protect(req: str) -> str: ...

@extism.import_fn("extism:host/user", "secret_unprotect")
def __host_secret_unprotect(req: str) -> str: ...

@extism.import_fn("extism:host/user", "audit_write")
def __host_audit_write(req: str) -> str: ...

@extism.import_fn("extism:host/user", "issue_raise")
def __host_issue_raise(req: str) -> str: ...

@extism.import_fn("extism:host/user", "issue_clear")
def __host_issue_clear(req: str) -> str: ...

@extism.import_fn("extism:host/user", "device_emit_discovered")
def __host_device_emit_discovered(req: str) -> str: ...

@extism.import_fn("extism:host/user", "device_emit_state")
def __host_device_emit_state(req: str) -> str: ...

@extism.import_fn("extism:host/user", "device_emit_availability")
def __host_device_emit_availability(req: str) -> str: ...

@extism.import_fn("extism:host/user", "device_emit_removed")
def __host_device_emit_removed(req: str) -> str: ...

@extism.import_fn("extism:host/user", "http_fetch")
def __host_http_fetch(req: str) -> str: ...

@extism.import_fn("extism:host/user", "devices_list")
def __host_devices_list(req: str) -> str: ...

@extism.import_fn("extism:host/user", "devices_get")
def __host_devices_get(req: str) -> str: ...

@extism.import_fn("extism:host/user", "devices_control")
def __host_devices_control(req: str) -> str: ...

@extism.import_fn("extism:host/user", "device_meta_get")
def __host_device_meta_get(req: str) -> str: ...

@extism.import_fn("extism:host/user", "device_meta_set")
def __host_device_meta_set(req: str) -> str: ...

@extism.import_fn("extism:host/user", "device_meta_delete")
def __host_device_meta_delete(req: str) -> str: ...

@extism.import_fn("extism:host/user", "scenes_list")
def __host_scenes_list(req: str) -> str: ...

@extism.import_fn("extism:host/user", "scenes_activate")
def __host_scenes_activate(req: str) -> str: ...

@extism.import_fn("extism:host/user", "settings_get")
def __host_settings_get(req: str) -> str: ...

@extism.import_fn("extism:host/user", "settings_set")
def __host_settings_set(req: str) -> str: ...

@extism.import_fn("extism:host/user", "storage_get")
def __host_storage_get(req: str) -> str: ...

@extism.import_fn("extism:host/user", "storage_put")
def __host_storage_put(req: str) -> str: ...

@extism.import_fn("extism:host/user", "storage_delete")
def __host_storage_delete(req: str) -> str: ...

@extism.import_fn("extism:host/user", "storage_exists")
def __host_storage_exists(req: str) -> str: ...

@extism.import_fn("extism:host/user", "cache_get")
def __host_cache_get(req: str) -> str: ...

@extism.import_fn("extism:host/user", "cache_set")
def __host_cache_set(req: str) -> str: ...

@extism.import_fn("extism:host/user", "cache_remove")
def __host_cache_remove(req: str) -> str: ...

@extism.import_fn("extism:host/user", "cache_get_delete")
def __host_cache_get_delete(req: str) -> str: ...

@extism.import_fn("extism:host/user", "mqtt_publish")
def __host_mqtt_publish(req: str) -> str: ...

@extism.import_fn("extism:host/user", "plugins_get_peers")
def __host_plugins_get_peers(req: str) -> str: ...

@extism.import_fn("extism:host/user", "plugins_invoke")
def __host_plugins_invoke(req: str) -> str: ...

@extism.import_fn("extism:host/user", "users_push_list")
def __host_users_push_list(req: str) -> str: ...

@extism.import_fn("extism:host/user", "users_push_delete")
def __host_users_push_delete(req: str) -> str: ...

@extism.import_fn("extism:host/user", "oauth_client_get_token")
def __host_oauth_client_get_token(req: str) -> str: ...

reeve.bind_host_imports(globals())

@extism.plugin_fn
def describe():
    reeve.exports.handle_describe(_describe)

@extism.plugin_fn
def send():
    reeve.exports.handle_send(_send)

@extism.plugin_fn
def test():
    reeve.exports.handle_test(_test)

@extism.plugin_fn
def handle_peer_call():
    reeve.exports.handle_peer_call(_handle_peer_call)

def _describe():
    return reeve.PluginDescriptor.notification_sink("Cache Probe", requested_permissions=["cache"])

def _test(input_str):
    try:
        value = reeve.cache_get("cache-probe")
        return [{"success": True, "value": value}]
    except reeve.PermissionDenied as e:
        return [{"success": False, "errorMessage": f"permission_denied code={e.permission_code}: {e}"}]

def _send(input_str):
    pass

def _handle_peer_call(caller_type_id, caller_instance_id, payload):
    return ""
