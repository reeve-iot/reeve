import sys, pathlib, json, pytest
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin.envelope import decode_response
from reeve_plugin.errors import PermissionDenied, SdkError


def test_ok_returns_value():
    assert decode_response(json.dumps({"ok": True, "value": {"a": 1}})) == {"a": 1}


def test_ok_null_value():
    assert decode_response(json.dumps({"ok": True, "value": None})) is None


def test_ok_missing_value_is_none():
    assert decode_response(json.dumps({"ok": True})) is None


def test_error_raises_typed():
    with pytest.raises(PermissionDenied) as ei:
        decode_response(json.dumps({"ok": False, "error": "permission_denied", "code": "cache", "message": "x"}))
    assert ei.value.permission_code == "cache"


def test_empty_response_is_sdk_error():
    with pytest.raises(SdkError):
        decode_response("")


def test_garbage_is_sdk_error():
    with pytest.raises(SdkError):
        decode_response("not json")
