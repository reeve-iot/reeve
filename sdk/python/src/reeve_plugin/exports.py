"""Export runners. They read the export input, call the author's callback, and
write the output, hiding the JSON-over-string ABI. The entry file's @plugin_fn
bodies are one-liners that delegate here.

I/O goes through a swappable shim so the runners are unit-testable without the
`extism` module (which only exists inside the wasm guest).

The host's WasmNotificationSinkProxy deserializes the guest's `test` output as a
bare List<ChannelResultWire>, not {"results": [...]}, so handle_test emits a bare
JSON array.
"""
from __future__ import annotations
import json
from typing import Any, Callable, Dict, List, Optional

from .descriptor import PluginDescriptor


class _ExtismIO:
    """Lazily binds to the real `extism` module inside the wasm guest."""

    def input_str(self) -> str:
        import extism  # noqa: PLC0415  (lazy — not available outside wasm)
        return extism.input_str()

    def output_str(self, s: str) -> None:
        import extism  # noqa: PLC0415
        extism.output_str(s)


_io: Any = _ExtismIO()


def _set_io(io: Any) -> None:
    """Test seam — swap in a FakeIO before calling any handler in tests."""
    global _io
    _io = io


def handle_describe(builder: Callable[[], PluginDescriptor]) -> None:
    """Call `builder()`, serialize the descriptor, and write it as the export output."""
    _io.output_str(builder().to_json())


def handle_execute(fn: Callable[[str, Dict[str, Any]], Optional[Dict[str, Any]]]) -> None:
    """Workflow-block execute handler.

    Input JSON: {"blockTypeId": str, "inputs": {str: any}}
    Output JSON: {"outputs": {str: any}}
    """
    req = json.loads(_io.input_str() or "{}")
    outputs = fn(req.get("blockTypeId", ""), req.get("inputs", {})) or {}
    _io.output_str(json.dumps({"outputs": outputs}, separators=(",", ":")))


def handle_send(fn: Callable[[str], None]) -> None:
    """Notification-sink send handler.

    Calls `fn(input_str)`. Exceptions propagate — extism-py surfaces an uncaught
    exception as the plugin error, which the host reports as a delivery failure.
    """
    fn(_io.input_str())
    _io.output_str("")


def handle_test(fn: Callable[[str], List[Dict[str, Any]]]) -> None:
    """Notification-sink test handler.

    The host WasmNotificationSinkProxy deserializes the output as
    List<ChannelResultWire> directly, so the output MUST be a bare JSON array
    (NOT {"results": [...]}). Each item: {channelName?: str, success: bool, errorMessage?: str}.
    """
    results = fn(_io.input_str()) or []
    _io.output_str(json.dumps(results, separators=(",", ":")))


def handle_request(fn: Callable[[str], str]) -> None:
    """HTTP-endpoint request handler.

    Input: raw request JSON string. Output: raw response JSON string.
    """
    _io.output_str(fn(_io.input_str()))


def handle_event(fn: Callable[[str], Optional[str]]) -> None:
    """Trigger / MQTT-subscriber / device-driver event handler.

    Input: event JSON string. Output: reply string (may be empty).
    """
    _io.output_str(fn(_io.input_str()) or "")


def handle_command(fn: Callable[[str], Optional[str]]) -> None:
    """Device-driver ``execute`` handler (canonical outbound command).

    The host pushes the raw DriverCommand JSON string
    ({"deviceSourceId","deviceType","values":[…]}) — NOT the workflow-block
    {"blockTypeId","inputs"} envelope, and it ignores the response. `fn` receives
    the raw command JSON string and returns a reply string (default "{}"). The guest
    owns all vendor translation (e.g. publishing via mqtt_publish inside `fn`).
    """
    _io.output_str(fn(_io.input_str()) or "{}")


def handle_peer_call(fn: Callable[[str, str, str], Optional[str]]) -> None:
    """Peer-RPC handler. Input envelope: {callerPluginTypeId, callerInstanceId, payload}.

    fn(caller_plugin_type_id: str, caller_instance_id: str, payload: str) -> str | None
    """
    call = json.loads(_io.input_str() or "{}")
    _io.output_str(fn(
        call.get("callerPluginTypeId", ""),
        call.get("callerInstanceId", ""),
        call.get("payload", ""),
    ) or "")
