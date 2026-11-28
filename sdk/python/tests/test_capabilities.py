import sys, pathlib, json, base64, pytest
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin import dispatch, capabilities, host
from reeve_plugin.http import HttpRequest
from reeve_plugin.errors import PermissionDenied


def bind(op, responder):
    dispatch._REGISTRY.clear()
    dispatch._REGISTRY[op] = responder



def _ok(value):
    """Wrap a value in the standard envelope the host always sends."""
    return json.dumps({"ok": True, "value": value})



def test_cache_get_returns_value():
    captured = {}
    def responder(req):
        captured["req"] = json.loads(req)
        return _ok({"value": "v"})
    bind("cache_get", responder)
    assert capabilities.cache_get("k") == "v"
    assert captured["req"] == {"key": "k"}


def test_cache_get_miss_returns_none():
    """Host omits the inner field on null (WhenWritingNull); must return None."""
    bind("cache_get", lambda req: _ok({}))
    assert capabilities.cache_get("missing") is None


def test_cache_get_denied_raises():
    bind("cache_get", lambda req: json.dumps({"ok": False, "error": "permission_denied", "code": "cache", "message": "x"}))
    with pytest.raises(PermissionDenied):
        capabilities.cache_get("k")


def test_cache_set_returns_true():
    bind("cache_set", lambda req: _ok({"value": True}))
    assert capabilities.cache_set("k", "v") is True


def test_cache_set_with_ttl_passes_ttl():
    captured = {}
    def responder(req):
        captured.update(json.loads(req))
        return _ok({"value": True})
    bind("cache_set", responder)
    assert capabilities.cache_set("k", "v", ttl_seconds=60) is True
    assert captured["ttlSeconds"] == 60


def test_cache_remove_returns_true():
    bind("cache_remove", lambda req: _ok({"value": True}))
    assert capabilities.cache_remove("k") is True


def test_cache_get_delete_hit():
    bind("cache_get_delete", lambda req: _ok({"value": "stored"}))
    assert capabilities.cache_get_delete("k") == "stored"


def test_cache_get_delete_miss_returns_none():
    bind("cache_get_delete", lambda req: _ok({}))
    assert capabilities.cache_get_delete("k") is None



def test_secret_protect_round_trip():
    raw = b"my-secret-data"
    protected_b64 = base64.b64encode(b"encrypted:" + raw).decode()
    bind("secret_protect", lambda req: _ok({"protectedB64": protected_b64}))
    result = host.secret_protect(raw)
    assert result == base64.b64decode(protected_b64)


def test_secret_unprotect_round_trip():
    original = b"my-secret-data"
    original_b64 = base64.b64encode(original).decode()
    bind("secret_unprotect", lambda req: _ok({"dataB64": original_b64}))
    result = host.secret_unprotect(b"encrypted-blob")
    assert result == original



def test_storage_get_hit_returns_bytes():
    data = b"\x01\x02\x03"
    b64 = base64.b64encode(data).decode()
    bind("storage_get", lambda req: _ok({"dataB64": b64}))
    assert capabilities.storage_get("k") == data


def test_storage_get_miss_returns_none():
    """Host omits dataB64 on null."""
    bind("storage_get", lambda req: _ok({}))
    assert capabilities.storage_get("k") is None


def test_storage_delete_true():
    bind("storage_delete", lambda req: _ok({"value": True}))
    assert capabilities.storage_delete("k") is True


def test_storage_delete_false():
    """Bug before fix: a record like {"value": False} is truthy as a dict; .get ensures False."""
    bind("storage_delete", lambda req: _ok({"value": False}))
    assert capabilities.storage_delete("k") is False


def test_storage_exists_true():
    bind("storage_exists", lambda req: _ok({"value": True}))
    assert capabilities.storage_exists("k") is True


def test_storage_exists_false():
    bind("storage_exists", lambda req: _ok({"value": False}))
    assert capabilities.storage_exists("k") is False



def test_settings_get_hit():
    bind("settings_get", lambda req: _ok({"value": "my-value"}))
    assert capabilities.settings_get("integ", "key") == "my-value"


def test_settings_get_miss_returns_none():
    bind("settings_get", lambda req: _ok({}))
    assert capabilities.settings_get("integ", "key") is None



def test_device_meta_get_hit():
    meta = {"model": "X1", "firmware": "1.2.3"}
    bind("device_meta_get", lambda req: _ok({"metadata": meta}))
    assert capabilities.device_meta_get("dev-123") == meta


def test_device_meta_get_miss_returns_none():
    bind("device_meta_get", lambda req: _ok({}))
    assert capabilities.device_meta_get("dev-unknown") is None



def test_mqtt_publish_returns_true():
    captured = {}
    def responder(req):
        captured.update(json.loads(req))
        return _ok({"value": True})
    bind("mqtt_publish", responder)
    result = capabilities.mqtt_publish("home/light", "ON", qos=1, retain=True)
    assert result is True
    assert captured == {"topic": "home/light", "payload": "ON", "qos": 1, "retain": True}



def test_http_fetch_round_trips_request_and_response():
    def responder(req):
        body = base64.b64encode(b"pong").decode()
        return json.dumps({"ok": True, "value": {"status": 200, "headers": {}, "bodyB64": body}})
    bind("http_fetch", responder)
    resp = capabilities.http_fetch(HttpRequest.post("https://x", b"ping"))
    assert resp.status == 200 and resp.text() == "pong"



def test_plugins_invoke_passes_three_fields():
    captured = {}
    def responder(req):
        captured.update(json.loads(req))
        return json.dumps({"ok": True, "value": "reply"})
    bind("plugins_invoke", responder)
    assert capabilities.plugins_invoke("acme.x", '{"op":"ping"}', None) == "reply"
    assert captured == {"pluginTypeId": "acme.x", "payload": '{"op":"ping"}'}



def test_log_is_fire_and_forget():
    calls = []
    dispatch._REGISTRY.clear()
    dispatch._REGISTRY["log"] = lambda level, message: calls.append((level, message))
    host.log(2, "hi")
    assert calls == [(2, "hi")]
