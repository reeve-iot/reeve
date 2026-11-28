import sys, pathlib, base64
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin.http import HttpRequest, HttpResponse


def test_request_post_to_wire_base64s_body():
    req = HttpRequest.post("https://x/y", body=b"hello", headers={"Content-Type": "text/plain"})
    wire = req.to_wire()
    assert wire["method"] == "POST"
    assert wire["url"] == "https://x/y"
    assert base64.b64decode(wire["bodyB64"]) == b"hello"
    assert wire["headers"]["Content-Type"] == "text/plain"


def test_request_get_omits_empty_body():
    wire = HttpRequest.get("https://x").to_wire()
    assert wire["method"] == "GET"
    assert "bodyB64" not in wire


def test_response_from_wire_decodes_body():
    resp = HttpResponse.from_wire({"status": 200, "headers": {"A": "b"}, "bodyB64": base64.b64encode(b"ok").decode()})
    assert resp.status == 200
    assert resp.headers == {"A": "b"}
    assert resp.body == b"ok"
    assert resp.text() == "ok"


def test_response_is_success_true_for_2xx():
    assert HttpResponse(status=200).is_success() is True
    assert HttpResponse(status=204).is_success() is True
    assert HttpResponse(status=299).is_success() is True


def test_response_is_success_false_outside_2xx():
    assert HttpResponse(status=199).is_success() is False
    assert HttpResponse(status=300).is_success() is False
    assert HttpResponse(status=404).is_success() is False
    assert HttpResponse(status=500).is_success() is False
