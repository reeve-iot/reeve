import sys, pathlib, json, pytest
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin import dispatch
from reeve_plugin.errors import SdkError, PermissionDenied


def setup_function(_):
    dispatch._REGISTRY.clear()


def test_bind_collects_host_prefixed_callables():
    def __host_cache_get(req): return json.dumps({"ok": True, "value": "v"})
    def not_a_host(): pass
    dispatch.bind_host_imports({"__host_cache_get": __host_cache_get, "not_a_host": not_a_host})
    assert "cache_get" in dispatch._REGISTRY
    assert "not_a_host" not in dispatch._REGISTRY


def test_call_host_round_trips_request_and_value():
    seen = {}
    def __host_cache_get(req):
        seen["req"] = req
        return json.dumps({"ok": True, "value": "hit"})
    dispatch.bind_host_imports({"__host_cache_get": __host_cache_get})
    assert dispatch.call_host("cache_get", {"key": "k"}) == "hit"
    assert json.loads(seen["req"]) == {"key": "k"}


def test_call_host_raises_typed_error():
    def __host_cache_get(req):
        return json.dumps({"ok": False, "error": "permission_denied", "code": "cache", "message": "x"})
    dispatch.bind_host_imports({"__host_cache_get": __host_cache_get})
    with pytest.raises(PermissionDenied):
        dispatch.call_host("cache_get", {"key": "k"})


def test_unbound_op_raises_sdk_error():
    with pytest.raises(SdkError):
        dispatch.call_host("cache_get", {"key": "k"})
