import sys, pathlib, json
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin import exports
from reeve_plugin.descriptor import PluginDescriptor, BlockDescriptor, PortDef


class FakeIO:
    def __init__(self, inp=""):
        self._in = inp
        self.out = None
    def input_str(self): return self._in
    def output_str(self, s): self.out = s


def test_handle_describe_emits_json(monkeypatch):
    io = FakeIO()
    exports._set_io(io)
    exports.handle_describe(lambda: PluginDescriptor.notification_sink("Hi"))
    assert json.loads(io.out)["kind"] == "notificationSink"


def test_handle_execute_dispatches_by_block_type():
    io = FakeIO(json.dumps({"blockTypeId": "add", "inputs": {"a": 1, "b": 2}}))
    exports._set_io(io)
    exports.handle_execute(lambda block_type_id, inputs: {"sum": inputs["a"] + inputs["b"]})
    assert json.loads(io.out) == {"outputs": {"sum": 3}}


def test_handle_test_emits_bare_array():
    """handle_test must emit a BARE JSON array, not {"results": [...]}."""
    io = FakeIO("")
    exports._set_io(io)
    exports.handle_test(lambda inp: [{"success": True}])
    assert json.loads(io.out) == [{"success": True}]


def test_handle_send_calls_callback_and_outputs_empty():
    io = FakeIO("notification-payload")
    exports._set_io(io)
    received = []
    exports.handle_send(lambda inp: received.append(inp))
    assert received == ["notification-payload"]
    assert io.out == ""



def test_handle_request_returns_fn_string():
    """handle_request passes input through fn and writes the string result."""
    req_body = json.dumps({"method": "GET", "path": "/ping"})
    io = FakeIO(req_body)
    exports._set_io(io)
    received = []
    def handler(inp: str) -> str:
        received.append(inp)
        return json.dumps({"status": 200, "body": "pong"})
    exports.handle_request(handler)
    assert received == [req_body]
    assert json.loads(io.out) == {"status": 200, "body": "pong"}


def test_handle_request_passes_raw_string_not_parsed():
    """fn receives the raw string — not a parsed object."""
    io = FakeIO("raw-opaque-input")
    exports._set_io(io)
    received = []
    exports.handle_request(lambda s: (received.append(s), "reply")[1])
    assert received == ["raw-opaque-input"]
    assert io.out == "reply"



def test_handle_event_returns_fn_output():
    event = json.dumps({"type": "button_press"})
    io = FakeIO(event)
    exports._set_io(io)
    exports.handle_event(lambda inp: "ack")
    assert io.out == "ack"


def test_handle_event_none_output_becomes_empty_string():
    """fn returning None → output is empty string (not 'None')."""
    io = FakeIO("evt")
    exports._set_io(io)
    exports.handle_event(lambda inp: None)
    assert io.out == ""


def test_handle_event_receives_raw_input():
    io = FakeIO("some-event")
    exports._set_io(io)
    received = []
    exports.handle_event(lambda s: (received.append(s), None)[1])
    assert received == ["some-event"]



def test_handle_command_passes_raw_driver_command_json():
    """handle_command feeds the raw DriverCommand JSON string to fn (not a block envelope)."""
    cmd = json.dumps({
        "deviceSourceId": "mqtt-switch-1",
        "deviceType": "Switch",
        "values": [{"key": "switch.isOn", "kind": "Toggle", "boolValue": True}],
    })
    io = FakeIO(cmd)
    exports._set_io(io)
    received = []
    exports.handle_command(lambda s: (received.append(s), "{}")[1])
    assert received == [cmd]
    assert io.out == "{}"


def test_handle_command_none_output_becomes_empty_object():
    """fn returning None → output is '{}' (the host ignores the body)."""
    io = FakeIO(json.dumps({"deviceSourceId": "x", "deviceType": "Switch", "values": []}))
    exports._set_io(io)
    exports.handle_command(lambda s: None)
    assert io.out == "{}"



def test_handle_peer_call_passes_all_three_args_and_returns_reply():
    """fn receives caller_plugin_type_id, caller_instance_id, payload; return value is the output."""
    envelope = json.dumps({
        "callerPluginTypeId": "acme.caller",
        "callerInstanceId": "id-1",
        "payload": "PING",
    })
    io = FakeIO(envelope)
    exports._set_io(io)
    received = []
    def fn(caller_plugin_type_id: str, caller_instance_id: str, payload: str) -> str:
        received.append((caller_plugin_type_id, caller_instance_id, payload))
        return "reply-from-peer"
    exports.handle_peer_call(fn)
    assert received == [("acme.caller", "id-1", "PING")]
    assert io.out == "reply-from-peer"


def test_handle_peer_call_fn_none_becomes_empty_string():
    envelope = json.dumps({"callerPluginTypeId": "x", "callerInstanceId": "y", "payload": "q"})
    io = FakeIO(envelope)
    exports._set_io(io)
    exports.handle_peer_call(lambda t, i, p: None)
    assert io.out == ""


def test_handle_peer_call_missing_fields_default_to_empty():
    """If the host envelope omits any field, fn receives empty strings for missing ones."""
    io = FakeIO(json.dumps({"callerPluginTypeId": "acme.caller", "callerInstanceId": "id-1"}))
    exports._set_io(io)
    received = []
    exports.handle_peer_call(lambda t, i, p: (received.append((t, i, p)), "")[1])
    assert received == [("acme.caller", "id-1", "")]
