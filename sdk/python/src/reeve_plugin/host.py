"""Baseline host imports (always available; no permission gate).

`log` is fire-and-forget with a (level:int, message:str) signature — it bypasses
the envelope ABI entirely (host import: (level:i64, msgPtr:i64) -> void).
The rest use the standard envelope round-trip via `call_host`.
"""
from __future__ import annotations
import base64
from typing import Any, Dict, Optional
from . import dispatch
from .dispatch import call_host

__all__ = [
    "log", "secret_protect", "secret_unprotect", "audit_write",
    "issue_raise", "issue_clear",
    "device_emit_discovered", "device_emit_state", "device_emit_availability", "device_emit_removed",
]

TRACE, DEBUG, INFO, WARN, ERROR, CRITICAL = 0, 1, 2, 3, 4, 5


def log(level: int, message: str) -> None:
    """Fire-and-forget log call — calls the raw (level, message) host import directly."""
    fn = dispatch.raw("log")
    if fn is not None:
        fn(int(level), str(message))


def secret_protect(data: bytes) -> bytes:
    out = call_host("secret_protect", {"dataB64": base64.b64encode(data).decode("ascii")})
    return base64.b64decode(out["protectedB64"])


def secret_unprotect(protected: bytes) -> bytes:
    out = call_host("secret_unprotect", {"protectedB64": base64.b64encode(protected).decode("ascii")})
    return base64.b64decode(out["dataB64"])


def audit_write(action: str, entity_type: str, entity_id: Optional[str] = None,
                metadata: Optional[Dict[str, Any]] = None) -> None:
    req: Dict[str, Any] = {"action": action, "entityType": entity_type}
    if entity_id is not None:
        req["entityId"] = entity_id
    if metadata is not None:
        req["metadata"] = metadata
    call_host("audit_write", req)


def issue_raise(code: str, severity: str, message: str, fix_hint: Optional[str] = None,
                repair_flow_id: Optional[str] = None,
                metadata: Optional[Dict[str, Any]] = None) -> None:
    req: Dict[str, Any] = {"code": code, "severity": severity, "message": message}
    if fix_hint is not None:
        req["fixHint"] = fix_hint
    if repair_flow_id is not None:
        req["repairFlowId"] = repair_flow_id
    if metadata is not None:
        req["metadata"] = metadata
    call_host("issue_raise", req)


def issue_clear(code: str) -> None:
    call_host("issue_clear", {"code": code})


def device_emit_discovered(discovered: Dict[str, Any]) -> None:
    """`discovered` is a typed discovered-device dict (must include deviceKind + sourceId)."""
    call_host("device_emit_discovered", discovered)


def device_emit_state(device_source_id: str, state_json: str) -> None:
    call_host("device_emit_state", {"deviceSourceId": device_source_id, "stateJson": state_json})


def device_emit_availability(device_source_id: str, online: bool) -> None:
    call_host("device_emit_availability", {"deviceSourceId": device_source_id, "online": online})


def device_emit_removed(device_source_id: str) -> None:
    call_host("device_emit_removed", {"deviceSourceId": device_source_id})
