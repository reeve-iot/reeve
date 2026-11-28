"""Encode requests / decode the host response envelope.

Wire envelope:
  success: {"ok": true,  "value": <any-or-null>}
  failure: {"ok": false, "error": "<reason>", "code": "<perm-or-null>", "message": "<human>"}
"""
from __future__ import annotations
import json
from typing import Any
from .errors import SdkError, map_error


def encode_request(request: Any) -> str:
    """Serialize a capability request (dict) to the JSON string the host reads.
    None becomes an empty object (ops with no args)."""
    try:
        return json.dumps({} if request is None else request, separators=(",", ":"))
    except (TypeError, ValueError) as exc:  # pragma: no cover - defensive
        raise SdkError(f"request encode failed: {exc}") from exc


def decode_response(resp_json: str) -> Any:
    """Parse an envelope; return `value` on ok, else raise the mapped HostError."""
    if not resp_json:
        raise SdkError("host returned an empty response")
    try:
        env = json.loads(resp_json)
    except ValueError as exc:
        raise SdkError(f"envelope decode failed: {exc}") from exc
    if not isinstance(env, dict):
        raise SdkError("envelope was not a JSON object")
    if env.get("ok"):
        return env.get("value")
    raise map_error(env.get("error"), env.get("code"), env.get("message"))
