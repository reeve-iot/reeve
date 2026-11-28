"""Gated host-capability wrappers (each requires the named permission grant; an
ungranted call raises PermissionDenied). One thin function per host op."""
from __future__ import annotations
import base64
from typing import Any, Dict, List, Optional
from .dispatch import call_host
from .http import HttpRequest, HttpResponse

__all__ = [
    "http_fetch",
    "devices_list", "devices_get", "devices_control",
    "device_meta_get", "device_meta_set", "device_meta_delete",
    "scenes_list", "scenes_activate",
    "settings_get", "settings_set",
    "storage_get", "storage_put", "storage_delete", "storage_exists",
    "cache_get", "cache_set", "cache_remove", "cache_get_delete",
    "mqtt_publish",
    "plugins_get_peers", "plugins_invoke",
    "users_push_list", "users_push_delete",
    "oauth_client_get_token",
]


def http_fetch(request: HttpRequest) -> HttpResponse:
    return HttpResponse.from_wire(call_host("http_fetch", request.to_wire()))


def devices_list() -> List[Any]:
    return call_host("devices_list", {})


def devices_get(device_id: str) -> Optional[Any]:
    return call_host("devices_get", {"deviceId": device_id})


def devices_control(device_id: str, command: Dict[str, Any]) -> Any:
    return call_host("devices_control", {"deviceId": device_id, "command": command})


def device_meta_get(device_id: str) -> Optional[Dict[str, Any]]:
    return call_host("device_meta_get", {"deviceId": device_id}).get("metadata")


def device_meta_set(device_id: str, metadata: Dict[str, Any]) -> None:
    call_host("device_meta_set", {"deviceId": device_id, "metadata": metadata})


def device_meta_delete(device_id: str) -> None:
    call_host("device_meta_delete", {"deviceId": device_id})


def scenes_list() -> List[Any]:
    return call_host("scenes_list", {})


def scenes_activate(scene_id: str) -> None:
    call_host("scenes_activate", {"sceneId": scene_id})


def settings_get(integration_key: str, setting_key: str) -> Optional[str]:
    return call_host("settings_get", {"integrationKey": integration_key, "settingKey": setting_key}).get("value")


def settings_set(integration_key: str, setting_key: str, value: Optional[str]) -> None:
    req: Dict[str, Any] = {"integrationKey": integration_key, "settingKey": setting_key}
    if value is not None:
        req["value"] = value
    call_host("settings_set", req)


def storage_get(key: str) -> Optional[bytes]:
    b64v = call_host("storage_get", {"key": key}).get("dataB64")
    return base64.b64decode(b64v) if b64v is not None else None


def storage_put(key: str, data: bytes) -> None:
    call_host("storage_put", {"key": key, "dataB64": base64.b64encode(data).decode("ascii")})


def storage_delete(key: str) -> bool:
    return bool(call_host("storage_delete", {"key": key}).get("value", False))


def storage_exists(key: str) -> bool:
    return bool(call_host("storage_exists", {"key": key}).get("value", False))


def cache_get(key: str) -> Optional[str]:
    return call_host("cache_get", {"key": key}).get("value")


def cache_set(key: str, value: str, ttl_seconds: int = 0) -> bool:
    req: Dict[str, Any] = {"key": key, "value": value}
    if ttl_seconds:
        req["ttlSeconds"] = ttl_seconds
    return bool(call_host("cache_set", req).get("value", False))


def cache_remove(key: str) -> bool:
    return bool(call_host("cache_remove", {"key": key}).get("value", False))


def cache_get_delete(key: str) -> Optional[str]:
    return call_host("cache_get_delete", {"key": key}).get("value")


def mqtt_publish(topic: str, payload: str = "", qos: int = 0, retain: bool = False) -> bool:
    return bool(call_host("mqtt_publish", {"topic": topic, "payload": payload, "qos": qos, "retain": retain}).get("value", False))


def plugins_get_peers() -> List[Any]:
    return call_host("plugins_get_peers", {})


def plugins_invoke(plugin_type_id: str, payload: str, instance_id: Optional[str] = None) -> str:
    req: Dict[str, Any] = {"pluginTypeId": plugin_type_id, "payload": payload}
    if instance_id is not None:
        req["instanceId"] = instance_id
    return call_host("plugins_invoke", req)


def users_push_list(user_id: str) -> List[Any]:
    return call_host("users_push_list", {"userId": user_id})


def users_push_delete(device_id: str) -> None:
    call_host("users_push_delete", {"deviceId": device_id})


def oauth_client_get_token(plugin_instance_id: str) -> Optional[str]:
    return call_host("oauth_client_get_token", {"pluginInstanceId": plugin_instance_id})
